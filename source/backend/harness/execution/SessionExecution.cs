using System.Runtime.ExceptionServices;
using Microsoft.Extensions.AI;
using Urd.Core.Concurrency;
using Urd.Core.Context;
using Urd.Core.Storage;
using Urd.Core.Compaction;
using Urd.Core.Harness.Mcp;
using Urd.Core.Sessions;
using Urd.Core.Providers;
using Urd.Core.Preferences;
using Urd.Core.Tools;
using Urd.Core.Usage;

namespace Urd.Core.Execution;

// Prepares each LLM request and settles its response; LlmResponseRunner owns stream cleanup.
internal sealed partial class SessionExecution : IDisposable {
  private readonly SessionBase session;
  private readonly SessionExecutionRecorder recorder;
  private readonly LlmSelection selection;
  private readonly SessionContextManager contexts;
  private readonly IRemoteMcpTools? remoteMcpTools;
  private readonly int maxRemoteToolCount;
  private IReadOnlyList<AIFunctionDeclaration>? remoteMcpDeclarations;
  private readonly ModelRun modelRun;
  private readonly SessionToolExecution toolExecution;
  private readonly SubagentActivity? subagentActivity;
  private readonly AIFunctionDeclaration? answerAgentDeclaration;
  private readonly PendingToolCalls pending;
  private readonly SessionLoop loop;
  private Task? titleWork;
  private TaskCompletionSource? titleCompletion;
  private RequestContextEstimate? contextEstimate;
  private ToolDraftBuffer? activeDrafts; // Protected by the draft gate, including at Stop.
  private readonly ManualCompactionRequest? manualCompactionRequest;
  private readonly string? compactionSkipReason;
  private const string NoCompactionCut = "No older history can be compacted without dropping recent context.";
  private const string NoCompactionModel = "History compaction could not run: No permitted model is available. Check the Small bucket and this chat’s provider selection.";
  private const string UnexpectedCompactionError = "History compaction failed unexpectedly. Previous context kept.";

  internal SessionExecution(SessionBase session, AsyncLock sessionLock, UrdStore store, ExecutionIdentity identity,
      Func<LlmSelection, LlmModel> getModel, LlmSelection selection,
      StartingContextBuilder startingContextBuilder, ToolCatalog toolCatalog, ModelConversation conversation,
      PendingToolCalls? pendingToolCalls = null, ManualCompactionRequest? compaction = null, string? compactionSkipReason = null,
      IRemoteMcpTools? remoteMcpTools = null) {
    this.sessionLock = sessionLock;
    this.store = store;
    recorder = new(session, store, sessionLock, identity);
    this.session = session;
    this.selection = selection;
    modelRun = new(selection, getModel, conversation);
    IReadOnlyList<AgentTool> tools = toolCatalog.ForFamily(selection.Family);
    this.remoteMcpTools = remoteMcpTools;
    maxRemoteToolCount = Math.Max(0, 128 - tools.Count);
    pending = pendingToolCalls ?? new PendingToolCalls();
    WorkingTime = new(TimeProvider.System, session.HintWorkingTimeChanged);
    subagentActivity = session.Kind == SessionKind.Subagent ? new() : null;
    toolExecution = new SessionToolExecution(session, recorder, tools, pending, selection.SupportsImages,
        toolCatalog, WorkingTime, stop.Token, subagentActivity);
    if (tools.OfType<AnswerAgentTool>().SingleOrDefault() is { } answerTool)
      answerAgentDeclaration = AgentToolDeclaration.Create(answerTool);
    loop = new(recorder, getModel, toolCatalog.Tools, session.WorkingDirectory);
    manualCompactionRequest = compaction;
    this.compactionSkipReason = compactionSkipReason;
    IsCompacting = compaction is not null;
    Activity = new(IsCompacting ? "Preparing compaction" : "Preparing execution");
    contexts = new(session, recorder, selection, startingContextBuilder, toolCatalog, pending, Activity, stop.Token);
  }

  internal SessionWorkingTimer? WorkingTime { get; }
  internal SessionActivityPhase Activity { get; }
  internal SubagentActivityValue? ReadSubagentActivity() {
    if (subagentActivity is null) return null;
    return toolExecution.ReadInvokingTool() is { } invoking
        ? new("runningTool", SubagentActivity.Limit(invoking.Name), SubagentActivity.Limit(invoking.Name), invoking.Label)
        : subagentActivity.Read();
  }
  internal IReadOnlyList<ActiveToolCall> ReadActivityCalls(int limit, out int additionalCount) =>
      toolExecution.ReadActiveCalls(limit, out additionalCount);
  internal bool HasActiveCall(Guid requestId, string callId) => toolExecution.HasActiveCall(requestId, callId);
  internal bool RequestCancelCall(Guid requestId, string callId) => toolExecution.RequestCancelCall(requestId, callId);
  internal ExecutionIdentity Identity => recorder.Identity;
  internal SessionExecutionRecorder Recorder => recorder;
  internal Guid ExecutionId => Identity.ExecutionId;
  internal bool IsStopping => stop.IsCancellationRequested;
  internal bool IsManualCompaction => manualCompactionRequest is not null;
  internal bool IsCompacting { get; set; }
  internal RequestContextEstimate? ContextEstimate => Volatile.Read(ref contextEstimate);
  internal void RetireContextEstimate() => Volatile.Write(ref contextEstimate, null);
  internal bool HasPendingTools => toolExecution.HasRunningBackgroundTools;
  internal BackgroundToolActivity? ReadBackgroundTools() => pending.ReadActivity(ExecutionId);

  // Refresh only a silent or safely retracted exchange. Never replay a tool.
  internal async Task<SessionLoop.Attempt> ExchangeAsync(LlmRequest request, bool recovering) {
    Activity.SetPhase("Preparing request");
    ToolDraftBuffer? drafts = CreateDrafts(request.RequestId);
    SessionLoop.Attempt attempt;
    // Each replacement consumes at least one newly persisted completion. No new
    // tools run until this exchange ends, so the number of refreshes is bounded.
    while (true) {
      try {
        attempt = await SendLlmRequestAsync(request, drafts, recovering: recovering,
            savedResult: backgroundResult?.Task);
        break;
      } catch (LlmResponseRunner.BackgroundResultReadyException) {
        RetireDrafts();
        RetireContextEstimate();
        session.PromptCache.Reset();
        modelRun.ResetContinuity();
        ClaimedLlmRequest? claim;
        using (await sessionLock.AcquireAsync(CancellationToken.None))
          claim = RefreshUnanswered(request.RequestId);
        if (claim is null || PrepareRequest(claim) is not { } updated)
          return new(CreateRequestResult(request.RequestId, new OutputRejectedException()), []);
        request = updated;
        drafts = CreateDrafts(request.RequestId);
      }
    }
    if (attempt.Result.Outcome != ExecutionOutcome.Completed)
      RetireDrafts();
    if (attempt.Result.Failure != ProviderFailure.ContextWindowExceeded || attempt.Result.OutputObserved
        || IsStopping || !await recorder.CanRetryOverflowAsync(request.RequestId))
      return attempt;

    RetireContextEstimate();
    try {
      LlmRequest? reduced = await CompactHistoryAsync(request.RequestId, CompactionReason.Overflow, stamp: request.Stamp);
      if (reduced is null) {
        string error = $"{NoCompactionCut} Shorten the input or use a larger-context model. ({attempt.Result.Error})";
        return attempt with { Result = attempt.Result with { Error = error } };
      }
      drafts = CreateDrafts(request.RequestId);
      return await SendLlmRequestAsync(reduced, drafts, allowAutomaticCompaction: false, recovering: recovering);
    } catch (Exception failure) {
      return new(CreateRequestResult(request.RequestId, failure), [], Drafts: drafts);
    }
  }

  internal async Task<bool> SaveResponseAsync(SessionLoop.Attempt attempt) {
    Activity.SetPhase("Finishing response");
    bool accepted;
    try {
      accepted = await recorder.CompleteRequestAsync(attempt.Result, attempt.Drafts);
    } catch (Exception failure) {
      attempt.Replacement?.ReportReplacement(session, Replacement.Completed, ResponseSave.Uncertain, failure);
      throw;
    }
    // Interruption can short-circuit the write or race a real save. Neither proves acceptance.
    attempt.Replacement?.ReportReplacement(session, Replacement.Completed, accepted switch {
      false => ResponseSave.Refused,
      true when recorder.IsInterrupted() => ResponseSave.UncertainAfterInterrupt,
      _ => ResponseSave.Accepted
    });
    return accepted;
  }

  internal Task<ExecutionOutcome> DispatchAsync(SessionLoop.Attempt attempt) {
    Activity.SetPhase(null);
    return toolExecution.RunBatchAsync(attempt.Result.RequestId, attempt.Result.ToolCalls ?? [], attempt.Offered, attempt.Stamp);
  }

  private async Task<ExecutionOutcome> RunCompactionAsync() {
    Activity.SetPhase("Preparing compaction");
    try {
      if (compactionSkipReason is not null)
        await recorder.RecordCompactionErrorAsync(compactionSkipReason);
      else if (await CompactHistoryAsync(null, CompactionReason.Manual, manualCompactionRequest!.Focus) is null)
        await recorder.RecordCompactionErrorAsync(NoCompactionCut);
      return IsStopping ? ExecutionOutcome.Cancelled : ExecutionOutcome.Completed;
    } catch (OperationCanceledException) when (IsStopping) {
      return ExecutionOutcome.Cancelled;
    } catch (CompactionSaveException) {
      throw;
    } catch (Exception failure) {
      await recorder.RecordCompactionErrorAsync(failure is CompactionFailureException
          ? failure.Message : UnexpectedCompactionError);
      return ExecutionOutcome.Failed;
    }
  }

  // Summary work runs outside the session lock. The commit rechecks Stop, revision and prior boundary.
  private async Task<LlmRequest?> CompactHistoryAsync(Guid? requestId, CompactionReason reason, string? focus = null,
      ModelHistory? currentHistory = null, ContextStamp? stamp = null) {
    HistoryCompactionPlan? plan = await contexts.CreateCompactionPlanAsync(requestId, reason, focus, currentHistory);
    if (plan is null)
      return null;
    Activity.SetPhase("Compacting history");
    await recorder.SetCompactingAsync(true);
    try {
      GeneratedCompactionSummary? result = await GenerateHistorySummaryAsync(plan);
      stop.Token.ThrowIfCancellationRequested();
      if (result is null) {
        if (reason == CompactionReason.Threshold)
          return null;
        throw new CompactionFailureException(NoCompactionModel);
      }
      bool saved;
      try {
        saved = await recorder.SaveCompactionAsync(plan, result);
      } catch (Exception failure) {
        throw new CompactionSaveException(failure);
      }
      if (!saved)
        throw new OperationCanceledException("The compaction boundary was rejected.");
      modelRun.ResetContinuity();
      return await contexts.ReadCompactedRequestAsync(requestId, reason, stamp);
    } finally {
      await recorder.SetCompactingAsync(IsManualCompaction);
      if (!IsManualCompaction)
        Activity.SetPhase("Preparing request");
    }
  }

  private async Task<GeneratedCompactionSummary?> GenerateHistorySummaryAsync(HistoryCompactionPlan plan) {
    try {
      IReadOnlyList<LlmSelection> candidates = await session.ListCompactionModelsAsync(selection, stop.Token);
      ProviderOperationException? unavailable = null;
      var usage = new UsageContext(session.Id, ExecutionId, "compaction") {
        WaitForResume = recorder.WaitForResumeAsync,
        ObserveProviderWait = ObserveProviderWait
      };
      foreach (LlmSelection candidate in candidates) {
        stop.Token.ThrowIfCancellationRequested();
        if (session.ReadSubagentProviders()?.Contains(candidate.Connection.Id) == false)
          continue;
        try {
          return await HistoryCompactor.GenerateSummaryAsync(modelRun.Resolve(candidate), plan, stop.Token, usage, WorkingTime);
        } catch (ProviderOperationException failure) when (failure.ModelUnavailableBeforeOutput) {
          unavailable = failure;
        }
      }
      stop.Token.ThrowIfCancellationRequested();
      if (unavailable is not null && plan.Reason != CompactionReason.Threshold)
        throw new CompactionFailureException($"{NoCompactionModel} ({unavailable.Message})", unavailable);
      return null;
    } catch (CompactionFailureException) {
      throw;
    } catch (OperationCanceledException) {
      throw;
    } catch (Exception failure) {
      string error = failure switch {
        ProviderOperationException { Failure: ProviderFailure.ContextWindowExceeded } =>
            $"History compaction failed: The summarization request exceeded the model's context window. Try a larger-context model. ({failure.Message})",
        ProviderOperationException or CompactionSummaryException => $"History compaction failed: {failure.Message}",
        _ => UnexpectedCompactionError
      };
      // A failed summary is not a rejection of the conversation request and must not trigger overflow recovery.
      throw new CompactionFailureException(error, failure);
    }
  }

  // Register the wait under the same session lock as the claim, before model work starts.
  internal Task TitleCompletion => titleCompletion?.Task ?? Task.CompletedTask;

  private async Task<StartingContext> BuildStartingContextAsync(LlmRequest request, bool recovering) {
    var plan = contexts.PlanStartingContext(request);
    if (!recovering && plan.Boundary == Guid.Empty && plan.NewMessages.Length > 0 && titleWork is null) {
      try {
        if (await recorder.TryClaimTitleAsync(() => titleCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously)))
          titleWork = GenerateTitleAsync(session.SelectTitlePrompt(plan.NewMessages), plan.Preferences);
      } catch (Exception failure) {
        // A failure after registering the wait but before starting the generator must not strand a rename.
        titleCompletion?.TrySetResult();
        throw new AuxiliaryExecutionException("Saving the title attempt failed.", failure);
      }
    }

    return await contexts.PrepareAsync(plan, loop, recovering);
  }

  private async Task SaveTitleOutcomeAsync(string state, string? error) {
    try {
      if (await recorder.RecordTitleOutcomeAsync(state, error))
        return;
      throw new AuxiliaryExecutionException("The title outcome no longer accepts this execution.");
    } catch (AuxiliaryExecutionException) {
      throw;
    } catch (Exception failure) {
      await recorder.ReportAuxiliaryFailureAsync(failure);
      throw new AuxiliaryExecutionException("Saving the title outcome failed.", failure);
    }
  }

  // A failed or cancelled generation publishes the truncated prompt as the final title; a rejected
  // fallback publication keeps the plain failure recording.
  private async Task SaveFallbackTitleAsync(string prompt, string error) {
    string? fallback = TitleGenerator.CreateFallback(prompt);
    if (fallback is not null && await recorder.PublishFallbackTitleAsync(fallback, error))
      return;
    await SaveTitleOutcomeAsync("failed", error);
  }

  // Only generation can fall back. Failure to save either title must stop the other work.
  private async Task GenerateTitleAsync(string prompt, UserPreferences captured) {
    Exception? fatal = null;
    try {
      try {
        AuxiliaryModelResolution model = await contexts.ResolvePrepassModelAsync(AuxiliaryModelPurpose.Title, captured, stop.Token);
        string title = await TitleGenerator.GenerateAsync(loop, model, prompt, stop.Token);
        await SaveGeneratedTitleAsync(title);
      } catch (Exception failure) when (failure is not AuxiliaryExecutionException) {
        string error = failure is OperationCanceledException && IsStopping
            ? "Title generation was cancelled." : failure.Message;
        await SaveFallbackTitleAsync(prompt, error);
      }
    } catch (Exception failure) {
      fatal = failure;
      throw;
    } finally {
      titleCompletion!.SetResult();
      await recorder.RecheckReadinessAsync(fatal);
    }
  }

  private async Task SaveGeneratedTitleAsync(string title) {
    try {
      if (await recorder.PublishTitleAsync(title))
        return;
      stop.Token.ThrowIfCancellationRequested();
      throw new AuxiliaryExecutionException("The generated title was rejected by its owner.");
    } catch (OperationCanceledException) when (IsStopping) {
      throw;
    } catch (Exception failure) {
      throw new AuxiliaryExecutionException("Saving the generated title failed.", failure);
    }
  }

  private async Task PrepareRemoteMcpToolsAsync() {
    if (remoteMcpTools is null || remoteMcpDeclarations is not null)
      return;
    IReadOnlyList<SavedMcpTool> discovered = await remoteMcpTools.DiscoverAsync(stop.Token);
    var tools = new List<RemoteMcpAgentTool>();
    var names = new HashSet<string>(StringComparer.Ordinal);
    int remainingSchema = 128 * 1024;
    foreach (SavedMcpTool saved in discovered) {
      if (tools.Count >= maxRemoteToolCount)
        break;
      if (string.IsNullOrWhiteSpace(saved.Tool.Name) || !RemoteMcpAgentTool.HasSupportedSchema(saved.Tool.InputSchema))
        continue;
      int size = saved.Tool.InputSchema.GetRawText().Length;
      if (size > 16 * 1024 || size > remainingSchema)
        continue;
      var tool = new RemoteMcpAgentTool(remoteMcpTools, saved);
      if (!names.Add(tool.Name))
        continue;
      tools.Add(tool);
      remainingSchema -= size;
    }
    remoteMcpDeclarations = tools.Select(AgentToolDeclaration.Create).ToArray();
    if (tools.Count > 0)
      toolExecution.AddRemoteTools(tools);
  }

  private async Task<SessionLoop.Attempt> SendLlmRequestAsync(
      LlmRequest request, ToolDraftBuffer? drafts, bool allowAutomaticCompaction = true, bool recovering = false,
      Task<Task>? savedResult = null) {
    LlmModel model;
    IReadOnlyList<ChatMessage> messages;
    IReadOnlyList<AIFunctionDeclaration> offeredTools;
    ChatOptions options;
    (long Tokens, int UnmeasuredMessages)? baseline = null;
    try {
      stop.Token.ThrowIfCancellationRequested();
      if (allowAutomaticCompaction)
        request = await CompactHistoryAsync(request.RequestId, CompactionReason.Threshold,
            currentHistory: request.Context, stamp: request.Stamp) ?? request;
      StartingContext context = contexts.ReuseOrRestore(request) ?? await BuildStartingContextAsync(request, recovering);
      await PrepareRemoteMcpToolsAsync();
      model = modelRun.Model;
      // Delegation policy can change between requests without rebuilding the saved starting context.
      // Remote tools are a live execution snapshot, not part of the persisted starting context.
      offeredTools = remoteMcpDeclarations is { Count: > 0 } remote ? [.. context.Tools, .. remote] : context.Tools;
      if (offeredTools.Any(tool => tool.Name == SubagentTool.ToolName)
          && !await session.CanDelegateAsync(stop.Token))
        offeredTools = offeredTools.Where(tool => tool.Name != SubagentTool.ToolName).ToArray();

      stop.Token.ThrowIfCancellationRequested();
      await StartRequestAsync(request.RequestId, context);
      (bool presented, ChatMessage? reminder) = session.Questions.ReadQuestionForRequest(request);
      if (presented && answerAgentDeclaration is { } answer && offeredTools.All(tool => tool.Name != answer.Name))
        offeredTools = [.. offeredTools, answer];
      if (request.Stamp is null)
        session.PromptCache.Reset();
      options = selection.CreateChatOptions();
      options.Tools = [.. offeredTools];
      (options.AdditionalProperties ??= new())[UsageContext.PropertyName] =
          new UsageContext(session.Id, ExecutionId, "conversation") {
            WaitForResume = recorder.WaitForResumeAsync,
            ObserveProviderWait = ObserveProviderWait,
            PromptCache = request.Stamp is { } sentStamp ? (session.PromptCache, sentStamp) : null
          };
      modelRun.AttachMainRequest(options, session.Id, recorder.PublishRateLimitRetryAsync);
      List<ChatMessage> input = [.. context.Instructions, .. request.Messages];
      if (reminder is not null)
        input.Add(reminder);
      if (request.Context?.UsageCheckpoint is { } checkpoint && checkpoint.Matches(selection))
        baseline = (checkpoint.Tokens, checkpoint.UnmeasuredMessages + (reminder is null ? 0 : 1));
      messages = LlmMessageProjection.AdaptForModel(input, selection.SupportsImages);
    } catch (Exception failure) {
      session.PromptCache.Reset();
      return new(CreateRequestResult(request.RequestId, failure), [], Drafts: drafts);
    }

    // The sent request's stamp: the storage claim, rebased when compaction re-read the context.
    ContextStamp? stamp = request.Stamp;

    await using RequestContextEstimate? estimate = RequestContextEstimate.SupportsModel(selection.ModelId)
        ? new(recorder.PublishContextEstimateAsync, baseline) : null;
    if (estimate is not null) {
      Volatile.Write(ref contextEstimate, estimate);
      options.AdditionalProperties[RequestContextEstimate.PropertyName] = estimate;
    }
    if (drafts is not null)
      options.AdditionalProperties[ToolDraftBuffer.PropertyName] = drafts;
    // The outer task signals a durable result. The inner delay is only for the
    // silent-first-read race; a long loop of opaque items has its own threshold.
    if (savedResult is not null)
      options.AdditionalProperties[ProviderRequests.BackgroundResultProperty] = savedResult;
    bool waitingOnTools = HasPendingTools || savedResult is not null;
    Task? backgroundReady = savedResult?.Unwrap();
    LlmResponseRunner.Result response = await ReadResponseAsync();
    bool stopping = waitingOnTools && IsStopping;
    OutputRecovery? replacement = null;
    if (response.Failure is ProviderOperationException { HitOutputLimit: true } limit) {
      var decision = await RetractLimitedResponseAsync(request.RequestId, drafts, waitingOnTools, stopping,
          response.Usage is not null, limit.OutputRecoveryId);
      if (decision.Retracted) {
        subagentActivity?.RetractResponse();
        if (savedResult?.IsCompletedSuccessfully == true) {
          decision.Observation?.ReportReplacement(session, Replacement.RefreshRequested);
          throw new LlmResponseRunner.BackgroundResultReadyException();
        }
        replacement = decision.Observation;
        // A rejected exchange never reaches RunBatchAsync. Replace only that provisional response,
        // once, without offering new calls; the execution can then park or deliver queued results.
        var stage = Replacement.PreparationFailed;
        try {
          modelRun.ResetContinuity();
          session.PromptCache.Reset();
          if (estimate is not null)
            await estimate.ResetOutputAsync();
          offeredTools = [];
          options.Tools = null;
          // Only silent waits can refresh this replacement. A second overflow cannot be retracted.
          options.AdditionalProperties.Remove(ProviderRequests.BackgroundResultProperty);
          stage = Replacement.ReadThrew;
          response = await ReadResponseAsync();
        } catch (Exception failure) {
          replacement?.ReportReplacement(session, stage, failure: failure);
          throw;
        }
      }
    }
    if (response.Failure is LlmResponseRunner.BackgroundResultReadyException ready) {
      replacement?.ReportReplacement(session, Replacement.RefreshRequested);
      throw ready;
    }
    LlmRequestResult result;
    try {
      result = CreateRequestResult(request.RequestId, response.Failure);
    } catch (Exception failure) when (replacement is not null) {
      replacement.ReportReplacement(session, Replacement.Failed, failure: failure);
      throw;
    }
    if (result.Outcome != ExecutionOutcome.Completed) {
      session.PromptCache.Reset();
      // A failed exchange can lead to compaction and another send under the same request ID.
      replacement?.ReportReplacement(session, result.Outcome switch {
        ExecutionOutcome.Failed => Replacement.Failed,
        _ when response.Failure is null => Replacement.CompletedThenStopped,
        _ => Replacement.Cancelled
      }, failure: result.Outcome == ExecutionOutcome.Failed ? response.Failure : null);
      replacement = null;
    }
    return new(result with {
      ToolCalls = result.Outcome == ExecutionOutcome.Completed ? response.ToolCalls : null,
      ProviderResponse = result.Outcome == ExecutionOutcome.Completed ? response.ProviderResponse : null,
      Usage = response.Usage,
      OutputObserved = response.OutputObserved,
      ResponseWarning = result.Outcome == ExecutionOutcome.Completed ? response.ResponseWarning : null
    }, offeredTools, stamp, replacement, drafts);

    Task<LlmResponseRunner.Result> ReadResponseAsync() {
      subagentActivity?.BeginResponse();
      return LlmResponseRunner.RunAsync(model, messages, options, request.RequestId, SaveChunkAsync,
          (callId, name) => RecordToolCallAsync(request.RequestId, callId, name, drafts),
          () => RequireSavedAsync(recorder.RetractResponseAsync(request.RequestId, drafts),
              static failure => new OutputSaveException(failure)),
          stop.Token, contextEstimate: estimate, timing: WorkingTime, activity: Activity, subagentActivity: subagentActivity,
          backgroundReady: backgroundReady);
    }
  }

  private async Task<(bool Retracted, OutputRecovery? Observation)> RetractLimitedResponseAsync(
      Guid requestId, ToolDraftBuffer? drafts, bool waitingOnTools, bool stopping, bool hasUsage, Guid? recoveryId) {
    Retraction decision;
    if (!waitingOnTools)
      decision = Retraction.NoPendingTools;
    else if (stopping)
      decision = Retraction.Stopping;
    else if (hasUsage)
      decision = Retraction.UsagePresent;
    else {
      try {
        decision = await recorder.RetractResponseAsync(requestId, drafts) ? Retraction.Retracted : Retraction.Refused;
      } catch (Exception failure) {
        OutputRecovery.ReportRetraction(session, requestId, recoveryId, Retraction.Uncertain, failure);
        throw;
      }
    }
    return (decision == Retraction.Retracted, OutputRecovery.ReportRetraction(session, requestId, recoveryId, decision));
  }

  private LlmRequestResult CreateRequestResult(Guid requestId, Exception? failure) {
    // A failed save is a session failure, not a failed LLM request.
    if (failure is OutputSaveException or RequestStartSaveException or CompactionSaveException or AuxiliaryExecutionException)
      ExceptionDispatchInfo.Throw(failure);

    bool stopped = stop.IsCancellationRequested;
    ExecutionOutcome outcome = failure switch {
      null when stopped => ExecutionOutcome.Cancelled,
      null => ExecutionOutcome.Completed,
      OutputRejectedException => ExecutionOutcome.Cancelled,
      OperationCanceledException when stopped => ExecutionOutcome.Cancelled,
      _ => ExecutionOutcome.Failed
    };
    string? error = outcome == ExecutionOutcome.Failed ? failure!.Message : null;
    return new(requestId, outcome, error, Failure: (failure as ProviderOperationException)?.Failure);
  }

  private Task StartRequestAsync(Guid requestId, StartingContext startingContext) =>
    RequireSavedAsync(recorder.StartRequestAsync(requestId, startingContext), static failure => new RequestStartSaveException(failure));

  private Task SaveChunkAsync(LlmResponseChunk chunk) =>
    RequireSavedAsync(recorder.RecordOutputAsync(chunk), static failure => new OutputSaveException(failure));

  private ToolDraftBuffer? CreateDrafts(Guid requestId) {
    lock (session.ToolDraftGate) {
      return activeDrafts = session.Kind == SessionKind.Primary && !IsStopping
          ? recorder.CreateToolDraftBuffer(requestId, ObserveDraft) : null;
    }
  }

  private void ObserveDraft() {
    WorkingTime?.ObserveModelPhase(ModelWorkingPhase.Unclassified);
    Activity.ObserveModelPhase(ModelWorkingPhase.Unclassified);
  }

  private void ObserveProviderWait(ProviderWaitReason? reason, DateTimeOffset? retryAt) {
    WorkingTime?.SetProviderWait(reason);
    Activity.SetProviderWait(reason, retryAt);
  }

  internal void RetireDrafts() {
    lock (session.ToolDraftGate) {
      activeDrafts?.Retire();
      activeDrafts = null;
    }
  }

  private Task RecordToolCallAsync(Guid requestId, string callId, string? name, ToolDraftBuffer? drafts) =>
    RequireSavedAsync(recorder.RecordToolCallAsync(requestId, callId, name, drafts), static failure => new OutputSaveException(failure));

  private static async Task RequireSavedAsync(Task<bool> save, Func<Exception, Exception> wrapFailure) {
    bool saved;
    try {
      saved = await save;
    } catch (Exception failure) {
      throw wrapFailure(failure);
    }
    if (!saved)
      throw new OutputRejectedException();
  }

#pragma warning disable S3871 // Private execution signals, not public exception contracts.
  // The session no longer accepts output from this execution.
  private sealed class OutputRejectedException : Exception;

  private sealed class CompactionFailureException(string message, Exception? inner = null) : Exception(message, inner);

  private sealed class CompactionSaveException(Exception inner) : Exception("Saving history compaction failed.", inner);

  private sealed class OutputSaveException(Exception inner) : Exception("Saving response output failed.", inner);

  private sealed class RequestStartSaveException(Exception inner) : Exception("Saving the request attempt failed.", inner);
#pragma warning restore S3871
}
