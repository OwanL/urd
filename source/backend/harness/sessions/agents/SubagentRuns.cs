using Urd.Core.Context;
using Urd.Core.Execution;
using Urd.Core.Preferences;
using Urd.Core.Providers;
using Urd.Core.Storage;
using Urd.Core.Tools;

namespace Urd.Core.Sessions;

// Runs bounded subagents and settles their resources.
internal sealed class SubagentRuns(
    UrdStore store, PreferenceManager preferences, ModelSelector? modelSelector, AgentQuestions questions,
    SessionRegistry registry, Func<SessionRecord, int, ModelBucket, SubagentSession> createChild, Func<Guid, Task> closeBrowserOwner,
    Func<Guid, CancellationToken, Task>? beforeChildStart = null) {
  // Runs one bounded child to its final report. The child is registered under the shutdown fence
  // before any of its work runs, cancellation stops and joins it, and its processes and registry
  // entry are released only after the run finishes. Cross-session waits hold no manager locks.
  internal async Task<SubagentRunResult> RunSubagentAsync(HarnessToolContext caller, SubagentRunRequest request,
      CancellationToken cancellation) {
    ArgumentNullException.ThrowIfNull(caller);
    ArgumentNullException.ThrowIfNull(request);
    SubagentAssignment assignment = await PrepareAssignmentAsync(caller, request, cancellation);

    SubagentSession? child = null;
    try {
      child = await CreateSubagentAsync(assignment, caller.Background, cancellation);
      if (child is null) {
        // Shutdown can publish its fence before signalling this owner.
        await WaitForOwnerCancellationAsync(cancellation);
        return Cancelled(Guid.Empty) with { OwnerCancelled = true };
      }
      return await RunChildAsync(child, assignment, cancellation);
    } finally {
      if (child is not null) {
        await CleanupChildAsync(child);
      }
    }
  }

  internal async Task<SubagentRunResult?> RejoinAsync(ExecutionIdentity parent, int depth, RecoveredDelegation call,
      ModelBucket bucket, CancellationToken cancellation) {
    if (call.Settlement is { } settled)
      return ReadReport(call.ChildId, settled);

    SubagentSession? child = null;
    SubagentSession? started = null;
    try {
      child = await registry.WithChildAdmissionAsync<SubagentSession>(parent, async () => {
        cancellation.ThrowIfCancellationRequested();
        SessionRecord record = store.Sessions.Read(call.ChildId)
            ?? throw new InvalidOperationException("The recovered subagent is missing.");
        SubagentSession reopened = createChild(record, depth, bucket);
        questions.TrackDelegation(call.ChildId, new(parent.SessionId, parent.ExecutionId, call.Background));
        await registry.RegisterChildAsync(reopened, parent.ExecutionId);
        return reopened;
      }, cancellation);
      if (child is not null) {
        if (beforeChildStart is not null)
          await beforeChildStart(child.Id, cancellation);
        started = await registry.WithChildAdmissionAsync(parent, async () => {
          RecoveredExecution run = store.Pauses.ReadExecution(child.Id)
              ?? throw new InvalidOperationException("The recovered subagent has no execution.");
          if (run.Id != call.ExecutionId)
            throw new InvalidOperationException("The recovered subagent execution changed.");
          await child.RestoreChildExecutionAsync(run, cancellation);
          return child;
        }, cancellation);
        if (started is not null)
          return await WaitForChildAsync(started, call.ExecutionId, cancellation);
      }
      // An ancestor or shutdown fenced admission before cancellation reached this call.
      // Keep the durable edge pending for the owner's cancellation or suspension decision.
      await Task.Delay(Timeout.InfiniteTimeSpan, cancellation);
      return null;
    } catch (OperationCanceledException) when (started is null && cancellation.IsCancellationRequested) {
      // Only an unstarted child can be settled from storage by the parent.
      return null;
    } finally {
      if (child is not null)
        await CleanupChildAsync(child);
    }
  }

  private async Task CleanupChildAsync(SubagentSession child) {
    Task? processCleanup = null;
    try {
      processCleanup = child.KillProcessesAsync();
      await Task.WhenAll(processCleanup, closeBrowserOwner(child.Id));
    } catch (Exception failure) {
      throw new ToolCleanupException("Subagent resource cleanup failed.", failure);
    } finally {
      // A pinned handle must not enqueue into a replacement mailbox after rejoin.
      await child.StopAcceptingUserMessagesAsync();
      questions.CloseRecipient(child.Id);
      await registry.UntrackChildAsync(child, retainForShutdown: processCleanup is { IsCompletedSuccessfully: false });
    }
  }

  // Reads the parent identity, inherits its working directory and resolves the receiving model.
  private async Task<SubagentAssignment> PrepareAssignmentAsync(HarnessToolContext caller,
      SubagentRunRequest request, CancellationToken cancellation) {
    ArgumentException.ThrowIfNullOrWhiteSpace(request.Task);
    SessionRecord parent = store.Sessions.Read(caller.SessionId)
        ?? throw new InvalidOperationException($"The calling session '{caller.SessionId}' does not exist.");
    UserPreferences captured = preferences.Read();
    int childDepth = GetChildDepth(parent, captured.MaxSubagentDepth);
    if (modelSelector is null)
      throw new InvalidOperationException("Subagent buckets require a configured model selector.");
    ModelBucket bucket = ModelSelector.ParseBucket(request.Bucket);
    LlmSelection selection = await modelSelector.ResolveSubagentAsync(bucket, captured,
        store.Sessions.ReadSubagentProviders(parent.Id), cancellation);
    return new(new(parent.Id, caller.ExecutionId, parent.HistoryRevision), childDepth, caller.RequestId, caller.CallId,
        parent.WorkingDirectory, request.Task, request.IncludeUserInput, bucket, selection);
  }

  private int GetChildDepth(SessionRecord parent, int maxDepth) {
    // The primary is at depth zero. Bound the walk even if the limit was lowered mid-run.
    SessionRecord ancestor = parent;
    for (int depth = 0; depth < maxDepth; depth++) {
      if (ancestor.Kind == SessionKind.Primary)
        return depth + 1;
      if (depth + 1 == maxDepth)
        break;
      ancestor = ancestor.ParentSessionId is Guid id && store.Sessions.Read(id) is { } record
          ? record : throw new InvalidOperationException("The calling session has no valid parent.");
    }
    throw NestingLimit(maxDepth);
  }

  private static InvalidOperationException NestingLimit(int maxDepth) =>
      new($"Subagent nesting limit reached ({maxDepth} levels below the primary). Finish the task without delegating.");

  private Task<SubagentSession?> CreateSubagentAsync(SubagentAssignment assignment, bool background,
      CancellationToken cancellation) =>
    registry.WithChildAdmissionAsync<SubagentSession>(assignment.Owner, async () => {
      cancellation.ThrowIfCancellationRequested();
      // Serialize admission with user toggles. The model may have returned a tool call from an
      // older request, or the provider may have been disabled while routing was in progress.
      if (store.Sessions.ReadSubagentProviders(assignment.Owner.SessionId) is { } allowed
          && !allowed.Contains(assignment.Selection.Connection.Id))
        throw new AuxiliaryModelUnavailableException("This session no longer allows the selected subagent provider.");
      // Serialize durable creation with the global depth setting as well.
      SessionRecord record = store.Preferences.WithCurrent(current => assignment.Depth > current.MaxSubagentDepth
          ? throw NestingLimit(current.MaxSubagentDepth)
          : store.Sessions.CreateSubagent(Guid.NewGuid(), assignment.Owner.SessionId, assignment.OwningCallId,
              assignment.WorkingDirectory, assignment.OwningRequestId));
      // Install ownership before publishing the handle or starting the assignment.
      var child = createChild(record, assignment.Depth, assignment.Bucket);
      questions.TrackDelegation(child.Id, new(assignment.Owner.SessionId, assignment.Owner.ExecutionId, background));
      // Children are deliberately absent from SessionCreated and the primary tab list.
      await registry.RegisterChildAsync(child, assignment.Owner.ExecutionId);
      return child;
    }, cancellation);

  private async Task<SubagentRunResult> RunChildAsync(SubagentSession child, SubagentAssignment assignment,
      CancellationToken cancellation) {
    Guid? executionId;
    try {
      if (beforeChildStart is not null)
        await beforeChildStart(child.Id, cancellation);
      executionId = await registry.WithChildAdmissionAsync<Guid?>(assignment.Owner, async () => {
        cancellation.ThrowIfCancellationRequested();
        // Capture and bind attachments before releasing the owner fence, using the resolved
        // main model (after any same-bucket fallback), not the parent's or prepass model.
        SubagentContextInput? context = assignment.IncludeUserInput
            ? store.Subagents.Read(assignment.Owner, assignment.OwningRequestId, assignment.OwningCallId,
                assignment.Selection.SupportsImages) : null;
        return await child.StartAssignmentAsync(assignment.Task, context, assignment.Selection);
      }, cancellation);
    } catch (OperationCanceledException failure) when (failure.CancellationToken == cancellation && cancellation.IsCancellationRequested) {
      await StopChildAsync(child);
      return Cancelled(child.Id) with { OwnerCancelled = true };
    } catch (Exception) {
      await StopChildAsync(child);
      throw;
    }
    if (executionId is { } started)
      return await WaitForChildAsync(child, started, cancellation);
    await WaitForOwnerCancellationAsync(cancellation);
    return Cancelled(child.Id) with { OwnerCancelled = true };
  }

  private static async Task WaitForOwnerCancellationAsync(CancellationToken cancellation) {
    try {
      await Task.Delay(Timeout.InfiniteTimeSpan, cancellation);
    } catch (OperationCanceledException) when (cancellation.IsCancellationRequested) {
      // The owning tool can now report cancellation without starting the child.
    }
  }

  private async Task<SubagentRunResult> WaitForChildAsync(SubagentSession child, Guid executionId,
      CancellationToken cancellation) {
    try {
      SessionExecutionResult outcome = await child.WaitForExecutionFinishAsync(executionId, cancellation);
      return ReadReport(child.Id, outcome);
    } catch (OperationCanceledException failure) {
      await StopChildAsync(child);
      // A cancelled wait does not supersede a report the child already committed.
      if (store.SessionExecutions.ReadSettlement(child.Id, executionId) is { Outcome: not ExecutionOutcome.Cancelled } saved)
        return ReadReport(child.Id, saved);
      return Cancelled(child.Id) with {
        OwnerCancelled = failure.CancellationToken == cancellation && cancellation.IsCancellationRequested
      };
    } catch {
      await StopChildAsync(child);
      throw;
    }
  }

  private static async Task StopChildAsync(SubagentSession child) {
    try {
      await child.StopExecutionAsync();
    } catch (Exception failure) {
      throw new ToolCleanupException("Subagent stop cleanup failed.", failure);
    }
  }

  private SubagentRunResult ReadReport(Guid childSessionId, SessionExecutionResult settled) {
    switch (settled.Outcome) {
      case ExecutionOutcome.Completed:
        string report = store.SessionExecutions.ReadFinalReport(childSessionId, settled.ExecutionId);
        return string.IsNullOrWhiteSpace(report)
            ? Error(childSessionId, "The subagent task produced no report.")
            : new(childSessionId, report, Error: null);
      case ExecutionOutcome.Cancelled:
        return Cancelled(childSessionId);
      default:
        return Error(childSessionId, settled.Error is { } failure
            ? $"The subagent task failed: {failure}" : "The subagent task failed.");
    }
  }

  private static SubagentRunResult Error(Guid childSessionId, string message) =>
      new(childSessionId, Report: null, Error: message);

  internal static SubagentRunResult Cancelled(Guid childSessionId) =>
      new(childSessionId, Report: null, Error: "The subagent task was cancelled.", Cancelled: true);

  // One prepared bounded child: ownership, inherited directory and its whole assignment.
  private sealed record SubagentAssignment(ExecutionIdentity Owner, int Depth, Guid OwningRequestId, string OwningCallId,
      string? WorkingDirectory, string Task, bool IncludeUserInput, ModelBucket Bucket, LlmSelection Selection);
}
