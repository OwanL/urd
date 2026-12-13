using Microsoft.Extensions.AI;
using Urd.Core.Context;
using Urd.Core.Compaction;
using Urd.Core.Concurrency;
using Urd.Core.MarkdownRendering;
using Urd.Core.Sessions;
using Urd.Core.Providers;
using Urd.Core.Preferences;
using Urd.Core.Storage;
using Urd.Core.Tools;

namespace Urd.Core.Execution;

// Persists request and tool progress under the session lock, rejecting stale or stopped work.
internal sealed class SessionExecutionRecorder(SessionBase session, UrdStore store, AsyncLock sessionLock,
    ExecutionIdentity identity, ISubagentRunner? subagents = null) {
  private readonly Dictionary<(string Purpose, string Channel), char> pendingPreviewSurrogates = [];
  private readonly MarkdownImageImports.Observer imageImports = store.MarkdownImageImports.ObserveExecution(identity, session.WorkingDirectory);
  // Published under the session guard; tool returns check it before formatting or waiting to save.
  private volatile bool interrupted;
  internal ExecutionIdentity Identity { get; } = identity;
  internal bool IsInterrupted() => interrupted;
  internal void BeginInterruptDrain() => interrupted = true;

  internal Task WaitForResumeAsync(PauseCause cause, string purpose, CancellationToken cancellation) =>
      session.WaitForResumeAsync(Identity, cause, purpose, cancellation);

  // Tool-specific saved arguments are not dispatched. The existing child and call are rejoined.
  internal IReadOnlyList<RecoveredDelegation> ReadRecoveredDelegations() => store.Pauses.ReadDelegations(Identity);

  internal async Task<SubagentRunResult?> RejoinSubagentAsync(RecoveredDelegation call, ModelBucket bucket,
      CancellationToken cancellation) {
    SubagentRunResult? report = await ((SessionManager)subagents!).RejoinSubagentAsync(Identity, session.SubagentDepth + 1,
        call, bucket, cancellation);
    if (report is not null)
      return report;

    // Cancellation beat child startup. A whole-run stop owns its saved tree (and an
    // interrupt must preserve it); only an individual cancellation ends this branch.
    using var _ = await sessionLock.AcquireAsync(CancellationToken.None);
    if (!CanRecord())
      return null;
    session.WriteToStore(() => store.Executions.CancelSavedDelegation(Identity, call));
    return SubagentRuns.Cancelled(call.ChildId) with { OwnerCancelled = true };
  }

  // One calling context per tool call. The manager owns both bounded child runs and the
  // question broker, so ask support derives from the same instance as subagent runs.
  internal HarnessToolContext CreateHarnessToolContext(string callId, bool background) =>
      new(Identity.SessionId, Identity.ExecutionId, callId,
          new ToolSessionServices(store.Sessions, subagents, (IAgentQuestions?)subagents)) { Background = background };

  internal async Task<ModelHistory> ReadModelHistoryAsync(Guid? requestId, CancellationToken cancellation) {
    Func<CancellationToken, ModelHistory> prepare;
    using (await sessionLock.AcquireAsync(cancellation)) {
      if (!CanRecord())
        throw new OperationCanceledException("The execution no longer accepts compaction.");
      prepare = store.Compactions.CaptureContext(session.Id, Identity.HistoryRevision,
          requestId is null ? null : Identity.ExecutionId, requestId);
    }

    ModelHistory history = prepare(cancellation);
    using (await sessionLock.AcquireAsync(cancellation)) {
      cancellation.ThrowIfCancellationRequested();
      if (!CanRecord())
        throw new OperationCanceledException("The execution no longer accepts compaction.");
    }
    return history;
  }

  internal async Task<IReadOnlyList<BackgroundToolCallInput>> ReadCompactionBackgroundCallsAsync(
      HistoryMessageLocation firstRetained) {
    using var _ = await sessionLock.AcquireAsync();
    if (!CanRecord())
      throw new OperationCanceledException("The execution no longer accepts compaction.");
    return store.Compactions.ReadBackgroundToolCalls(session.Id, session.HistoryRevision, firstRetained);
  }

  internal async Task<bool> SaveCompactionAsync(HistoryCompactionPlan plan, GeneratedCompactionSummary result) {
    using var _ = await sessionLock.AcquireAsync();
    if (!CanRecord())
      return false;
    bool saved = session.WriteToStore(() => store.Compactions.Save(
        session.Id, Identity.ExecutionId, session.HistoryRevision, plan, result));
    if (saved)
      session.PublishChange();
    return saved;
  }

  internal async Task SetCompactingAsync(bool compacting) {
    using var _ = await sessionLock.AcquireAsync();
    if (OwnsExecution && session.CanRecordExecution(Identity.ExecutionId, allowStopping: true)) {
      session.CurrentExecution!.SetCompacting(compacting);
      session.PublishChange();
    }
  }

  internal async Task PublishRateLimitRetryAsync(DateTimeOffset? retryAt) {
    using var _ = await sessionLock.AcquireAsync();
    if (!CanRecord(allowStopping: retryAt is null))
      return;

    SessionExecutionDriver execution = session.CurrentExecution!;
    if (execution.RateLimitRetryAt == retryAt)
      return;
    execution.RateLimitRetryAt = retryAt;
    session.PublishChange();
  }

  internal async Task RecordCompactionErrorAsync(string? error) {
    using var _ = await sessionLock.AcquireAsync();
    if (OwnsExecution && session.CanRecordExecution(Identity.ExecutionId, allowStopping: true))
      session.WriteToStore(() => store.Compactions.RecordError(session.Id, Identity.ExecutionId, error));
  }

  internal async Task<bool> CanRetryOverflowAsync(Guid requestId) {
    using var _ = await sessionLock.AcquireAsync();
    return OwnsExecution && session.CanRecordExecution(Identity.ExecutionId)
        && store.Executions.CanRetryOverflow(session.Id, Identity.ExecutionId, requestId);
  }

  internal Task<bool> StartRequestAsync(Guid requestId, StartingContext startingContext) =>
    RecordChangeAsync(() => session.WriteToStore(() => store.Executions.StartRequest(Identity, requestId, startingContext)));

  internal async Task<bool> RecordOutputAsync(LlmResponseChunk chunk) {
    using var _ = await sessionLock.AcquireAsync();
    if (!CanRecord()
        || !store.LlmResponses.Append(Identity, chunk, out TranscriptTailExtent? tailExtent))
      return false;

    imageImports.Observe(chunk);
    session.PublishChange(tailExtent: tailExtent);
    return true;
  }

  internal async Task<bool> RecordToolCallAsync(Guid requestId, string callId, string? name, ToolDraftBuffer? drafts = null) {
    using var _ = await sessionLock.AcquireAsync();
    if (!CanRecord())
      return false;

    Guid? entryId = drafts?.FindEntryId(callId);
    if (session.WriteToStore(() => store.LlmResponses.RecordToolCall(Identity, requestId, callId, name, entryId))
        is not { } reservedId)
      return false;

    // Stop takes this same lock, so it cannot retire a draft between commit and promotion.
    if (drafts is not null && reservedId == entryId)
      drafts.Promote(reservedId);
    imageImports.CloseResponse();
    session.PublishChange();
    session.PublishRowFactsDirty();
    return true;
  }

  internal async Task<bool> RetractResponseAsync(Guid requestId, ToolDraftBuffer? drafts = null) {
    using var _ = await sessionLock.AcquireAsync();
    if (!CanRecord())
      return false;
    var result = session.WriteToStore(() => store.LlmResponses.DiscardProvisionalResponse(Identity, requestId));
    if (!result.Accepted)
      return false;

    drafts?.Reset();
    imageImports.CloseResponse();
    session.PublishChange(transcriptRemoved: result.RemovedEntries);
    return true;
  }

  internal Task<bool> CompleteRequestAsync(LlmRequestResult outcome, ToolDraftBuffer? drafts = null) =>
    RecordChangeAsync(() => interrupted || store.LlmResponses.CompleteRequest(Identity, outcome),
      allowStopping: outcome.Outcome != ExecutionOutcome.Completed, afterSave: () => {
        if (outcome.Outcome != ExecutionOutcome.Completed)
          session.PublishRowFactsDirty();
        session.CurrentExecution!.RetireContextEstimate();
        drafts?.Retire();
        imageImports.CloseResponse();
        if (!interrupted && outcome.Outcome == ExecutionOutcome.Completed && outcome.ResponseWarning is { } warning)
          session.RecordProviderResponseWarning(warning);
      });

  internal ToolDraftBuffer CreateToolDraftBuffer(Guid requestId, Action? observeDraft = null) =>
      new(Identity.ExecutionId, requestId, session.ToolDraftGate, session.PublishToolDraft, observeDraft);

  internal async Task PublishContextEstimateAsync(RequestContextEstimate estimate, CancellationToken cancellation) {
    using var _ = await sessionLock.AcquireAsync(cancellation);
    if (CanRecord() && ReferenceEquals(session.CurrentExecution!.ContextEstimate, estimate))
      session.PublishChange();
  }

  internal Task JoinImageImportsAsync() => imageImports.JoinAsync();

  internal Task<bool> TryStartToolAsync(Guid requestId, string callId, bool runInBackground = false) =>
    RecordChangeAsync(() => store.Tools.TryStart(Identity, requestId, callId, runInBackground),
        afterSave: session.PublishRowFactsDirty);

  internal Task<bool> CompleteToolAsync(Guid requestId, LlmToolResult result) =>
    RecordChangeAsync(() => store.Tools.Complete(Identity, requestId, result), allowStopping: true,
        afterSave: session.PublishRowFactsDirty);

  internal void ReportToolProgress(Guid requestId, string callId, ToolOutput output) =>
      session.PublishToolProgress(new(Identity.ExecutionId, requestId, callId, output.Text));

  internal void ClearToolProgress(Guid requestId, string callId) =>
      session.PublishToolProgress(new(Identity.ExecutionId, requestId, callId, null));

  internal Task<bool> TryClaimTitleAsync() => RecordChangeAsync(() => store.Prepass.TryClaimTitle(Identity));

  internal Task<bool> PublishTitleAsync(string title) => RecordTitleAsync(() => store.Prepass.PublishTitle(Identity, title));

  internal Task<bool> PublishFallbackTitleAsync(string title, string? error) =>
      RecordTitleAsync(() => store.Prepass.PublishFallbackTitle(Identity, title, error), isFallback: true);

  private async Task<bool> RecordTitleAsync(Func<string?> publish, bool isFallback = false) {
    using var _ = await sessionLock.AcquireAsync();
    if (!CanRecord(allowStopping: isFallback) || session.WriteToStore(publish) is not { } title)
      return false;

    // The fallback is a prompt excerpt, which can be raw delegation arguments for a child.
    if (!isFallback)
      session.SetActivityTitle(title);
    if (session is SubagentSession child)
      store.PublishChildSummaryChange(child.ParentSessionId);
    session.PublishChange(title);
    return true;
  }

  // Running updates are fenced by Stop; terminal results may commit while Stop drains the parent.
  internal Task<bool> RecordPruningProgressAsync(Guid boundaryId, StartingResourcePruningStatus status,
      IReadOnlyList<PrepassResource> candidates, IReadOnlyList<string>? resultIds) =>
      RecordChangeAsync(() => store.Prepass.WritePruningProgress(Identity, boundaryId, status, candidates, resultIds),
          allowStopping: status.State != "running");

  internal Task<bool> RecordTitleOutcomeAsync(string state, string? error) =>
      RecordChangeAsync(() => store.Prepass.RecordTitleOutcome(Identity, state, error), allowStopping: true);

  internal async Task<bool> RecordPrepassPreviewAsync(string purpose, string? output = null, string? reasoning = null) {
    using var _ = await sessionLock.AcquireAsync();
    if (!CanRecord())
      return false;

    char? pendingOutput = ReadPending(purpose, "output");
    char? pendingReasoning = ReadPending(purpose, "reasoning");
    PrepassPreviewWrite recorded = session.WriteToStore(() => store.Prepass.RecordPreview(
        Identity, purpose, output, reasoning, pendingOutput, pendingReasoning));
    if (!recorded.Accepted)
      return false;

    SavePending(purpose, "output", recorded.PendingOutput);
    SavePending(purpose, "reasoning", recorded.PendingReasoning);
    session.PublishChange();
    return true;
  }

  internal Task ReportAuxiliaryFailureAsync(Exception failure) => RecheckReadinessAsync(failure);

  internal async Task RecheckReadinessAsync(Exception? failure = null) {
    using var _ = await sessionLock.AcquireAsync();
    if (OwnsExecution)
      session.CurrentExecution!.RecheckReadiness(failure);
  }

  // Under the session lock. A resumed execution can reuse both ID and revision, but not its recorder.
  private bool OwnsExecution => ReferenceEquals(session.CurrentExecution?.Recorder, this);

  private bool CanRecord(bool allowStopping = false) =>
      OwnsExecution && session.CanRecordExecution(Identity, allowStopping);

  internal async Task<AuxiliaryConversationRecorder?> CreateConversationAsync(Guid conversationId, string purpose,
      AuxiliaryModelResolution model, IReadOnlyList<ChatMessage> input, IReadOnlyList<AIFunctionDeclaration> tools) {
    bool created = await RecordChangeAsync(() => store.Prepass.RecordModel(Identity, purpose, model)
        && store.AuxiliaryConversations.Create(Identity, conversationId, purpose, model.Selection, input, tools));
    return created ? new(this, store.AuxiliaryConversations, conversationId, purpose) : null;
  }

  internal (char? Output, char? Reasoning) ReadPendingPreview(string purpose) =>
      (ReadPending(purpose, "output"), ReadPending(purpose, "reasoning"));

  internal void RestorePendingPreview(string purpose, (char? Output, char? Reasoning) pending) {
    SavePending(purpose, "output", pending.Output);
    SavePending(purpose, "reasoning", pending.Reasoning);
  }

  private char? ReadPending(string purpose, string channel) =>
      pendingPreviewSurrogates.TryGetValue((purpose, channel), out char pending) ? pending : null;

  private void SavePending(string purpose, string channel, char? pending) {
    var key = (purpose, channel);
    if (pending is { } character)
      pendingPreviewSurrogates[key] = character;
    else
      pendingPreviewSurrogates.Remove(key);
  }

  internal async Task<bool> RecordChangeAsync(Func<bool> record, bool allowStopping = false, Action? afterSave = null) {
    using var _ = await sessionLock.AcquireAsync();
    if (!CanRecord(allowStopping) || !session.WriteToStore(record))
      return false;

    afterSave?.Invoke();
    session.PublishChange();
    return true;
  }
}
