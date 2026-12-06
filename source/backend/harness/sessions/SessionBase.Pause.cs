using Urd.Core.Concurrency;
using Urd.Core.Execution;
using Urd.Core.Storage;

namespace Urd.Core.Sessions;

public abstract partial class SessionBase {
  private SessionPause[] pauses;
  private IReadOnlyList<SessionPause>? PauseNotices => pauses.Length == 0 ? null : pauses;

  // This does not settle the driver: tool ownership, including the parent's pending call,
  // stays in place while the drained provider request waits for an explicit user command.
  internal async Task WaitForResumeAsync(ExecutionIdentity identity, PauseCause cause, string purpose,
      CancellationToken cancellation) {
    ExecutionPauseStorage.PauseWait? wait = null;
    using (await sessionLock.AcquireAsync(cancellation)) {
      cancellation.ThrowIfCancellationRequested();
      if (!cause.IsCurrentBinding())
        return;
      if (IsAcceptingWork && CanRecordExecution(identity)) {
        wait = WriteToStore(() => store.Pauses.Register(identity, cause, purpose));
        RefreshPauses();
      }
    }
    if (wait is null) {
      await Task.Delay(Timeout.InfiniteTimeSpan, cancellation);
      return;
    }

    try {
      await PublishPrimaryPauseChangeAsync(wait.PrimaryId);
      await wait.Resume.Task.WaitAsync(cancellation);
    } finally {
      using (await sessionLock.AcquireAsync(CancellationToken.None)) {
        WriteToStore(() => store.Pauses.Release(wait, CurrentExecution?.IsDrainingInterrupt == true));
        RefreshPauses();
      }
      await PublishPrimaryPauseChangeAsync(wait.PrimaryId);
    }
  }

  private Task PublishPrimaryPauseChangeAsync(Guid primaryId) => primaryId == Id || manager is null
      ? Task.CompletedTask : manager.PublishPrimaryPauseChangeAsync(primaryId);

  // Caller holds the session lock.
  internal void RefreshPauses() {
    pauses = store.Pauses.ReadNotices(Id);
    PublishChange();
  }

  internal async Task PublishSavedPauseAsync() {
    using var _ = await sessionLock.AcquireAsync();
    if (!closed)
      RefreshPauses();
  }

  internal bool IsInterrupted => pauses.Any(pause => pause.Reason == PauseReason.Interrupted);

  internal ValueTask<AsyncLock.Lease> LockAsync(CancellationToken cancellation = default) => sessionLock.AcquireAsync(cancellation);

  private bool AllowsInterruption => !needsAttention && !messageEditing.IsEditing;

  private StopAction? ReadStopAction(SessionSnapshot snapshot) {
    if (!IsPrimary || !AllowsInterruption || snapshot.AdmissionFenced || snapshot.StopRequested
        || snapshot.UnsettledExecutionId is not { } executionId)
      return null;
    if (CurrentExecution is { } owner)
      return owner.ExecutionId == executionId && !owner.HasInterruptIntent ? StopAction.Interrupt : null;
    return snapshot.Pauses is { Count: > 0 } ? StopAction.EndPaused : null;
  }

  // The root and all live descendants are guarded for the decision and cancellation signals.
  internal StopReceipt StopTree(Guid executionId, SessionBase[] tree, StopAction? expectedAction) {
    ThrowIfClosed();
    return executionController.StopTree(executionId, tree, expectedAction, allowsInterruption: IsPrimary && AllowsInterruption);
  }

  // Caller holds the session lock.
  internal void PublishInterruptRecovery() {
    if (needsAttention) {
      RefreshPauses();
      return;
    }
    pauses = store.Pauses.ReadNotices(Id);
    MarkNeedsAttention();
  }

  internal Task PublishPrimaryInterruptRecoveryAsync(ExecutionIdentity primary) =>
      manager?.PublishInterruptRecoveryAsync(primary) ?? Task.CompletedTask;

  internal async Task PublishInterruptRecoveryAsync(ExecutionIdentity primary) {
    using var _ = await sessionLock.AcquireAsync();
    if (!closed && CurrentExecution is { } current && current.Identity == primary)
      PublishInterruptRecovery();
  }

  internal void InterruptTreeForShutdown(SessionBase[] tree) {
    if (AllowsInterruption)
      executionController.InterruptTreeForShutdown(tree);
  }

  // Cancellation has drained, including pending subagent calls. Only now can Send or Continue
  // acquire a new driver for the same execution, or Stop durably end the saved tree.
  internal void FinishInterruptDrain(SessionExecutionDriver execution) {
    WorkingTimeCheckpoint? checkpoint = execution.WorkingTime?.Finish();
    bool removed = WriteToStore(() => store.Executions.FinishInterrupt(execution.Identity, checkpoint));
    Questions.FinishExecution(failedConversation: false);
    executionController.ReleaseDriver(execution, interrupted: true);
    notifications.ClearToolDrafts();
    completionPending = false;
    status.Update(store.Snapshots.ReadPersisted(Id), execution: null);
    pauses = store.Pauses.ReadNotices(Id);
    PublishChange(transcriptRemoved: removed);
  }

  private bool CanResume(SessionSnapshot snapshot) => IsPrimary && CanStartWork
      && pauses.Length != 0 && !snapshot.AdmissionFenced && !snapshot.StopRequested && snapshot.UnsettledExecutionId is not null;

  // Caller holds the session lock and a user command has committed resume for the tree.
  internal TaskCompletionSource RestoreExecutionAfterUnlock(RecoveredExecution recovery) =>
      StartExecutionAfterUnlock(recovery.Id, recovery.Selection, recovery.Compaction, recovering: true);

  // Caller holds the session lock; no execution owner exists to publish this settlement.
  internal void PublishColdStop(Guid executionId) {
    manualCompaction.Invalidate("Queued compaction skipped because the paused execution ended.");
    status.Settled(new(executionId, ExecutionOutcome.Cancelled));
    inputs.RefreshWaitingPrompts();
    RefreshPauses();
  }

  internal async Task<T?> WithChildOwnerAsync<T>(ExecutionIdentity? owner,
      Func<Task<T?>> admit, CancellationToken cancellation) {
    using var _ = await sessionLock.AcquireAsync(cancellation);
    if (CurrentExecution is { IsStopping: true } or { IsDrainingInterrupt: true })
      return default;
    if (!CanStartWork || CurrentExecution is not { } current || owner is { } expected && current.Identity != expected)
      throw new InvalidOperationException("The owning execution cannot admit the delegation.");
    return await admit();
  }

  // Registry and ancestors remain fenced until the child start signal is released.
  internal async Task RestoreChildExecutionAsync(RecoveredExecution recovery, CancellationToken cancellation) {
    TaskCompletionSource start;
    using (await sessionLock.AcquireAsync(cancellation)) {
      cancellation.ThrowIfCancellationRequested();
      if (!CanStartWork || CurrentExecution is not null)
        throw new InvalidOperationException("The recovered child cannot accept an execution.");
      start = RestoreExecutionAfterUnlock(recovery);
    }
    start.SetResult();
  }
}
