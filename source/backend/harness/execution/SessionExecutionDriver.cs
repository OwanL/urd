using Urd.Core.Sessions;
using Urd.Core.Concurrency;
using Urd.Core.Storage;
using Urd.Core.Tools;

namespace Urd.Core.Execution;

// Drives one execution through requests, background waits and saved settlement.
// Live state uses the owning session's lock; provider work and cleanup joins run outside it.
internal sealed class SessionExecutionDriver(SessionBase session, AsyncLock sessionLock, SessionExecution execution, UrdStore store) {
  private readonly TaskCompletionSource<SessionExecutionResult> settlement = new(TaskCreationOptions.RunContinuationsAsynchronously);
  private TaskCompletionSource? executionWake;
  private Exception? backgroundToolFailure;
  private bool savingSettlement;

  internal ExecutionIdentity Identity => execution.Identity;
  internal SessionExecutionRecorder Recorder => execution.Recorder;
  internal SessionWorkingTimer? WorkingTime => execution.WorkingTime;
  internal Guid ExecutionId => Identity.ExecutionId;
  // A live provider pause can resume without replacing the driver. Change its generation under the session lock.
  internal Guid? ResumeOperationId { get; set; }
  internal bool IsDrainingInterrupt => HasInterruptIntent && !InterruptDrainFailed;
  internal bool HasInterruptIntent => Recorder.IsInterrupted();
  internal bool InterruptDrainFailed { get; private set; }
  internal void BeginInterruptDrain() => Recorder.BeginInterruptDrain();
  internal bool IsStopping => execution.IsStopping;
  internal bool IsCompacting => execution.IsCompacting;
  internal bool IsManualCompaction => execution.IsManualCompaction;
  internal RequestContextEstimate? ContextEstimate => execution.ContextEstimate;
  internal void RetireContextEstimate() => execution.RetireContextEstimate();
  internal void SetCompacting(bool value) => execution.IsCompacting = value;
  internal bool IsWaitingForBackgroundTools { get; private set; }
  // Caller holds the session lock. The published waiting state can outlast the parked wait.
  internal bool IsParkedOnBackgroundTools => executionWake is not null && IsWaitingForBackgroundTools && execution.HasPendingTools;
  internal SubagentActivityValue? ReadSubagentActivity() => execution.ReadSubagentActivity();
  internal BackgroundToolActivity? ReadBackgroundTools() => execution.ReadBackgroundTools();
  internal ActivityPhase? ReadActivityPhase() => execution.Activity.Read();
  internal IReadOnlyList<ActiveToolCall> ReadActivityCalls(int limit, out int additionalCount) =>
      execution.ReadActivityCalls(limit, out additionalCount);
  internal bool HasActiveCall(Guid requestId, string callId) => execution.HasActiveCall(requestId, callId);
  internal bool RequestCancelCall(Guid requestId, string callId) => execution.RequestCancelCall(requestId, callId);
  internal DateTimeOffset? RateLimitRetryAt { get; set; }
  internal Task<SessionExecutionResult> Settlement => settlement.Task;
  internal bool CanCloseAfterFailure { get; private set; }

  // Caller holds the session lock. The driver joins callbacks before settlement.
  internal Task StopAsync() {
    Wake();
    session.Questions.FailPresentedQuestion();
    return execution.StopAsync();
  }

  // Caller holds the session lock. Notifications never join their own tool task.
  internal void ReportToolOutcome(Exception? failure) {
    if (failure is not null) {
      backgroundToolFailure ??= failure;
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
    execution.Activity.SetPhase(null);
    session.Questions.UnparkBackgroundWait(ExecutionId);
    executionWake.TrySetResult();
    executionWake = null;
  }

  // Called under the session lock only after cleanup and successful settlement persistence.
  internal void Release() {
    execution.Dispose();
    IsWaitingForBackgroundTools = false;
    Wake();
  }

  internal async Task RunAsync(Task lockReleased, ClaimedLlmRequest? firstRequest, bool recovering) {
    try {
      await lockReleased;
      WorkingTime?.Start();
      if (recovering) {
        execution.Activity.SetPhase(null);
        await execution.RejoinSubagentsAsync();
      }
      if (execution.IsManualCompaction) {
        await AdvanceAsync(recovering && store.Compactions.HasSavedSummary(Identity.ExecutionId)
            ? ExecutionOutcome.Completed : await execution.RunCompactionAsync());
        return;
      }
      ClaimedLlmRequest? claim;
      bool initialPromptRemoved;
      using (await sessionLock.AcquireAsync()) {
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
        ExecutionOutcome outcome = request is null ? ExecutionOutcome.Cancelled : await execution.RunRequestAsync(request, recovering);
        recovering = false;
        claim = await AdvanceAsync(outcome);
      }
    } catch (Exception failure) {
      // A save/cleanup fault fences immediately, but still owns every task and callback.
      Task stopCallbacks;
      ExecutionIdentity? faultedPrimary = null;
      using (await sessionLock.AcquireAsync()) {
        // A restored driver can own the same run ID. Never fence that owner from a released driver.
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
        stopCallbacks = StopAsync();
        session.Questions.FailUndeliveredNonWaking();
      }
      if (faultedPrimary is { } primary && primary.SessionId != session.Id) {
        try {
          await session.PublishPrimaryInterruptRecoveryAsync(primary);
        } catch (Exception publishFailure) {
          failure = new AggregateException(failure, publishFailure);
        }
      }
      Task drained = Task.WhenAll(stopCallbacks, execution.JoinOwnedWorkAsync());
      bool safeToClose = savingSettlement;
      try {
        await drained;
      } catch (Exception cleanupFailure) {
        safeToClose = false;
        failure = new AggregateException(failure, drained.Exception ?? cleanupFailure);
      }
      try {
        if (safeToClose)
          execution.Dispose();
        else
          execution.CloseSocket();
      } catch (Exception cleanupFailure) {
        safeToClose = false;
        failure = new AggregateException(failure, cleanupFailure);
      }
      using (await sessionLock.AcquireAsync()) {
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
    ExecutionIdentity? primary = session.WriteToStore(() => store.Executions.FenceFaultedInterrupt(Identity));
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
      Task stopCallbacks;
      using (await sessionLock.AcquireAsync()) {
        ThrowIfExecutionFailed();
        if (outcome == ExecutionOutcome.Completed && !IsStopping) {
          ClaimedLlmRequest? next = ClaimContinuation();
          if (next is not null)
            return next;
          bool hasPendingTools = execution.HasPendingTools;
          if (hasPendingTools || execution.HasPendingAuxiliary) {
            // Install the wait under the same lock as all input/completion/Stop signals.
            executionWake = new(TaskCreationOptions.RunContinuationsAsynchronously);
            wake = executionWake.Task;
            WorkingTime?.Park(hasPendingTools);
            execution.Activity.SetPhase(hasPendingTools ? "Waiting for tools" : "Finishing title");
            if (hasPendingTools)
              session.Questions.ParkBackgroundWait(ExecutionId);
            if (hasPendingTools && !IsWaitingForBackgroundTools) {
              IsWaitingForBackgroundTools = true;
              session.PublishChange();
            }
          }
        }
        if (wake is null)
          execution.Activity.SetPhase("Finishing up");
        stopCallbacks = outcome != ExecutionOutcome.Completed || IsStopping
            ? StopAsync() : execution.StopCallbacks;
      }
      // A parked execution can outlast the provider connection, even if it still looks open.
      if (wake is not null)
        execution.RetireSocket();
      await WaitOrJoinAsync(wake, stopCallbacks);
      // Notifications are hints; always recheck durable request readiness.
      if (wake is null) {
        using (await sessionLock.AcquireAsync()) {
          ThrowIfExecutionFailed();
          // A late Stop must join its newly installed callback task too.
          settled = execution.StopCallbacks.IsCompletedSuccessfully;
          if (settled) {
            if (IsDrainingInterrupt) {
              (wakeStart, wakeFailure) = session.FinishInterruptDrain(this);
              settlement.TrySetCanceled();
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

  // Terminal provider failure and Stop cancel first. Even successful completion joins
  // remaining callback/notification ownership before the final guarded decision.
  private Task WaitOrJoinAsync(Task? wake, Task stopCallbacks) =>
      wake ?? Task.WhenAll(stopCallbacks, execution.JoinOwnedWorkAsync());

  private ClaimedLlmRequest? ClaimInitialRequest(bool recovering) =>
      (recovering ? store.Executions.CaptureInterruptedRequest(Identity) : null) ?? ClaimContinuation();

  // The driver still owns the claim while preparing outside both locks. Stop may win before
  // preparation ends; never offer a partial context or advance the send-attempt marker then.
  private LlmRequest? PrepareRequest(ClaimedLlmRequest claim) {
    try {
      return claim.Prepare(execution.StopToken);
    } catch (OperationCanceledException) when (execution.StopToken.IsCancellationRequested) {
      return null;
    }
  }

  // Caller holds the session lock. Admission cannot slip between recheck and settlement.
  private ClaimedLlmRequest? ClaimContinuation() {
    session.AdmitPromptsBeforeClaim();
    ClaimedLlmRequest? next = execution.IsManualCompaction ? null
        : session.Questions.ClaimNextRequest(Identity, execution.HasPendingTools);
    if (next is not null) {
      IsWaitingForBackgroundTools = false;
      session.InvalidatePromptQueueEntries();
      session.PublishChange();
    }
    return next;
  }

  private void ThrowIfExecutionFailed() {
    if (backgroundToolFailure is not null)
      throw new AggregateException("Tool cleanup or result recording failed.", backgroundToolFailure);
  }
}
