using Urd.Core.Sessions;
using Urd.Core.Providers;
using Urd.Core.Concurrency;
using Urd.Core.Storage;

namespace Urd.Core.Execution;

// Drives one execution through requests, background waits and saved settlement.
// Live state uses the owning session's lock; provider work and cleanup joins run outside it.
internal sealed partial class SessionExecution {
  private readonly AsyncLock sessionLock;
  private readonly UrdStore store;
  private readonly CancellationTokenSource stop = new();
  private Task? stopCallbacks;
  private readonly TaskCompletionSource<SessionExecutionResult> settlement = new(TaskCreationOptions.RunContinuationsAsynchronously);
  private TaskCompletionSource? executionWake;
  private TaskCompletionSource<Task>? backgroundResult;

  // Both the claim and the save notification run under the session lock. Give a
  // concurrent answer time to arrive before retiring an otherwise silent stream.
  internal void NotifyBackgroundResult() {
    if (backgroundResult is { Task.IsCompleted: false } signal)
      signal.SetResult(Task.Delay(TimeSpan.FromSeconds(30), session.BackgroundResultClock, stop.Token));
  }
  private Exception? workFailure;
  private bool savingSettlement;

  // A live provider pause can resume without replacing the execution. Change its generation under the session lock.
  internal Guid? ResumeOperationId { get; set; }
  internal bool IsDrainingInterrupt => HasInterruptIntent && !InterruptDrainFailed;
  internal bool HasInterruptIntent => recorder.IsInterrupted();
  internal bool InterruptDrainFailed { get; private set; }
  internal void BeginInterruptDrain() => recorder.BeginInterruptDrain();
  internal bool IsWaitingForBackgroundTools { get; private set; }
  // Caller holds the session lock. The published waiting state can outlast the parked wait.
  internal bool IsParkedOnBackgroundTools => executionWake is not null && IsWaitingForBackgroundTools && HasPendingTools;
  // Title-only work keeps the run open but deliberately does not advance working time.
  internal ActivityPhase? AuxiliaryWait => executionWake is not null && !HasPendingTools && HasPendingAuxiliary
      ? Activity.Read() : null;
  internal DateTimeOffset? RateLimitRetryAt { get; set; }
  internal Task<SessionExecutionResult> Settlement => settlement.Task;
  internal bool CanCloseAfterFailure { get; private set; }

  private bool HasPendingAuxiliary => titleWork is not null && Volatile.Read(ref titleFinished) == 0;
  private Task JoinOwnedWorkAsync() => Task.WhenAll(toolExecution.JoinAsync(),
      titleWork ?? Task.CompletedTask, recorder.JoinImageImportsAsync());

  // Completes once every callback registered on the stop token has finished.
  private Task StopCallbacks => stopCallbacks ?? Task.CompletedTask;

  // Called by the session while it holds its lock. Repeated calls share one task.
  internal Task StopAsync() {
    Wake();
    session.Questions.FailPresentedQuestion();
    if (stopCallbacks is not null)
      return stopCallbacks;
    Activity.Stop();
    lock (session.ToolDraftGate) {
      stopCallbacks = stop.CancelAsync();
      RetireDrafts();
    }
    toolExecution.CancelBackgroundTools();
    return stopCallbacks;
  }

  // Dispose only after all owned work and Stop callbacks have finished.
  public void Dispose() {
    modelRun.Dispose();
    stop.Dispose();
  }

  // Caller holds the session lock. Never join the notifying task here.
  internal void RecheckReadiness(Exception? failure) {
    if (failure is not null) {
      workFailure ??= failure;
      session.MarkNeedsAttention();
      _ = StopAsync();
    } else {
      Wake();
      if (IsWaitingForBackgroundTools)
        session.PublishSnapshotHint();
    }
  }

  // Caller holds the session lock.
  internal void Wake() {
    if (executionWake is null)
      return;
    WorkingTime?.Wake();
    Activity.SetPhase(null);
    session.Questions.UnparkBackgroundWait(ExecutionId);
    executionWake.TrySetResult();
    executionWake = null;
  }

  // Called under the session lock only after cleanup and successful settlement persistence.
  internal void Release() {
    Dispose();
    IsWaitingForBackgroundTools = false;
    Wake();
  }

  internal async Task RunAsync(Task lockReleased, ClaimedLlmRequest? firstRequest, bool recovering) {
    try {
      await lockReleased;
      WorkingTime?.Start();
      if (recovering) {
        Activity.SetPhase(null);
        await toolExecution.RejoinSubagentsAsync();
      }
      if (IsManualCompaction) {
        await AdvanceAsync(recovering && store.Compactions.HasSavedSummary(Identity.ExecutionId)
            ? ExecutionOutcome.Completed : await RunCompactionAsync());
        return;
      }
      ClaimedLlmRequest? claim;
      bool initialPromptRemoved;
      using (await sessionLock.AcquireAsync(CancellationToken.None)) {
        claim = IsStopping ? null : firstRequest ?? ClaimInitialRequest(recovering);
        initialPromptRemoved = claim is null && !IsStopping && !recovering
            && store.PromptQueue.InitialPromptRemoved(Identity.SessionId, ExecutionId);
      }
      if (claim is null) {
        if (!IsStopping && !recovering && !initialPromptRemoved)
          throw new InvalidOperationException("The execution has no initial request and was not stopped.");
        claim = await AdvanceAsync(IsStopping || initialPromptRemoved ? ExecutionOutcome.Cancelled : ExecutionOutcome.Completed);
      }

      while (claim is not null) {
        LlmRequest? request = PrepareRequest(claim);
        ExecutionOutcome outcome = request is null ? ExecutionOutcome.Cancelled : await loop.RunMainAsync(this, request, recovering);
        recovering = false;
        claim = await AdvanceAsync(outcome);
      }
    } catch (Exception failure) {
      // A save/cleanup fault fences immediately, but still owns every task and callback.
      Task callbacks;
      ExecutionIdentity? faultedPrimary = null;
      using (await sessionLock.AcquireAsync(CancellationToken.None)) {
        // A restored execution can own the same run ID. Never fence that owner from a released execution.
        if (session.CurrentExecution is { } owner && !ReferenceEquals(owner, this)) {
          settlement.TrySetException(failure);
          _ = settlement.Task.Exception;
          return;
        }
        if (IsDrainingInterrupt) {
          InterruptDrainFailed = true;
          try {
            faultedPrimary = FenceFaultedInterrupt();
          } catch (Exception fenceFailure) {
            failure = new AggregateException(failure, fenceFailure);
          }
        }
        session.MarkNeedsAttention();
        callbacks = StopAsync();
        session.Questions.FailUndeliveredNonWaking();
      }
      if (faultedPrimary is { } primary && primary.SessionId != session.Id) {
        try {
          await session.PublishPrimaryInterruptRecoveryAsync(primary);
        } catch (Exception publishFailure) {
          failure = new AggregateException(failure, publishFailure);
        }
      }
      Task drained = Task.WhenAll(callbacks, JoinOwnedWorkAsync());
      bool safeToClose = savingSettlement;
      try {
        await drained;
      } catch (Exception cleanupFailure) {
        safeToClose = false;
        failure = new AggregateException(failure, drained.Exception ?? cleanupFailure);
      }
      try {
        if (safeToClose)
          Dispose();
        else
          modelRun.Dispose();
      } catch (Exception cleanupFailure) {
        safeToClose = false;
        failure = new AggregateException(failure, cleanupFailure);
      }
      using (await sessionLock.AcquireAsync(CancellationToken.None)) {
        _ = WorkingTime?.Finish();
        CanCloseAfterFailure = safeToClose;
        settlement.TrySetException(failure);
        _ = settlement.Task.Exception; // Observed even if nobody is waiting yet.
        if (safeToClose)
          session.PublishChange();
      }
    }
  }

  // Caller holds the session lock. Shutdown can retry a failed fence write before joining.
  internal ExecutionIdentity? FenceFaultedInterrupt() {
    ExecutionIdentity? primary = session.WriteToStore(() => store.SessionExecutions.FenceFaultedInterrupt(Identity));
    session.PublishRowFactsDirty();
    session.RefreshPauses();
    return primary;
  }

  private async Task<ClaimedLlmRequest?> AdvanceAsync(ExecutionOutcome outcome) {
    bool settled = false;
    bool notifyCompletion = false;
    TaskCompletionSource? wakeStart = null;
    Exception? wakeFailure = null;
    while (!settled) {
      Task? wake = null;
      Task callbacks;
      using (await sessionLock.AcquireAsync(CancellationToken.None)) {
        ThrowIfExecutionFailed();
        if (outcome == ExecutionOutcome.Completed && !IsStopping) {
          ClaimedLlmRequest? next = ClaimContinuation();
          if (next is not null)
            return next;
          bool hasPendingTools = HasPendingTools;
          if (hasPendingTools || HasPendingAuxiliary) {
            // Install the wait under the same lock as all input/completion/Stop signals.
            executionWake = new(TaskCreationOptions.RunContinuationsAsynchronously);
            wake = executionWake.Task;
            WorkingTime?.Park(hasPendingTools);
            Activity.SetPhase(hasPendingTools ? "Waiting for tools" : "Finishing title");
            if (hasPendingTools)
              session.Questions.ParkBackgroundWait(ExecutionId);
            if (hasPendingTools && !IsWaitingForBackgroundTools) {
              IsWaitingForBackgroundTools = true;
              session.PublishChange();
            }
          }
        }
        if (wake is null)
          Activity.SetPhase("Finishing up");
        callbacks = outcome != ExecutionOutcome.Completed || IsStopping
            ? StopAsync() : StopCallbacks;
      }
      // A parked execution can outlast the provider connection, even if it still looks open.
      if (wake is not null)
        modelRun.ResetContinuity();
      await (wake ?? Task.WhenAll(callbacks, JoinOwnedWorkAsync()));
      // Notifications are hints; always recheck durable request readiness.
      if (wake is null) {
        using (await sessionLock.AcquireAsync(CancellationToken.None)) {
          ThrowIfExecutionFailed();
          // A late Stop must join its newly installed callback task too.
          settled = StopCallbacks.IsCompletedSuccessfully;
          if (settled) {
            if (IsDrainingInterrupt) {
              (wakeStart, wakeFailure) = session.FinishInterruptDrain(this);
              settlement.TrySetCanceled(CancellationToken.None);
              break;
            }
            if (outcome == ExecutionOutcome.Completed && !IsStopping) {
              ClaimedLlmRequest? next = ClaimContinuation();
              if (next is not null)
                return next;
            }
            // Only a failure after successfully joining this run can permit explicit close.
            savingSettlement = true;
            var (saved, nextInput) = session.SaveSettlement(ExecutionId, outcome == ExecutionOutcome.Completed && IsStopping
                ? ExecutionOutcome.Cancelled : outcome, WorkingTime?.Finish());
            savingSettlement = false;
            wakeStart = session.FinishExecution(this, saved, nextInput, out notifyCompletion);
            settlement.TrySetResult(saved);
          }
        }
      }
    }
    // The waking run gates on this start signal, so release it only outside the settlement lock.
    if (wakeFailure is not null)
      wakeStart!.SetException(wakeFailure);
    else
      wakeStart?.SetResult();
    if (notifyCompletion)
      session.NotifyCompletion();
    return null;
  }

  // Re-arm under the same lock as each claim. A later tool or user answer may
  // finish while the replacement is waiting, even on the same request ID.
  private void WatchBackgroundResults() {
    backgroundResult = HasPendingTools && selection.Connection.Route == ProviderRoute.ChatGpt
        ? new(TaskCreationOptions.RunContinuationsAsynchronously) : null;
  }

  private ClaimedLlmRequest? ClaimInitialRequest(bool recovering) {
    if (!recovering || store.SessionExecutions.CaptureInterruptedRequest(Identity) is not { } claim)
      return ClaimContinuation();
    return selection.Connection.Route == ProviderRoute.ChatGpt ? RefreshUnanswered(claim.RequestId) ?? claim : claim;
  }

  private ClaimedLlmRequest? RefreshUnanswered(Guid requestId) {
    if (IsStopping || !ReferenceEquals(session.CurrentExecution, this) || !session.CanRecordExecution(ExecutionId))
      return null;
    var updated = session.WriteToStore(() => store.SessionExecutions.RefreshUnansweredRequest(Identity, requestId));
    WatchBackgroundResults();
    if (updated is not null)
      session.PublishChange();
    return updated;
  }

  // The execution still owns the claim while preparing outside both locks. Stop may win before
  // preparation ends; never offer a partial context or advance the send-attempt marker then.
  private LlmRequest? PrepareRequest(ClaimedLlmRequest claim) {
    try {
      return claim.Prepare(stop.Token);
    } catch (OperationCanceledException) when (stop.Token.IsCancellationRequested) {
      return null;
    }
  }

  // Caller holds the session lock. Admission cannot slip between recheck and settlement.
  private ClaimedLlmRequest? ClaimContinuation() {
    ClaimedLlmRequest? next = session.CreateNextRequest(this);
    if (next is not null) {
      WatchBackgroundResults();
      IsWaitingForBackgroundTools = false;
      session.InvalidatePromptQueueEntries();
      session.PublishChange();
    }
    return next;
  }

  private void ThrowIfExecutionFailed() {
    if (workFailure is not null)
      throw new AggregateException("Tool cleanup or result recording failed.", workFailure);
  }
}
