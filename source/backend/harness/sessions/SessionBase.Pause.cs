using Urd.Core.Concurrency;
using Urd.Core.Execution;
using Urd.Core.Storage;

namespace Urd.Core.Sessions;

public abstract partial class SessionBase {
  private SessionPause[] pauses;
  private IReadOnlyList<SessionPause>? PauseNotices => pauses.Length == 0 ? null : pauses;

  // This does not settle the execution: tool ownership, including the parent's pending call,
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

  private StopAction? ReadStopAction(SessionSnapshot snapshot, InterruptControl? interrupt) {
    if (!IsPrimary || !AllowsInterruption || snapshot.AdmissionFenced || snapshot.UnsettledExecutionId is not { } executionId)
      return null;
    if (interrupt?.PendingResumeOperationId is not null)
      return StopAction.Interrupt;
    if (snapshot.StopRequested)
      return null;
    if (CurrentExecution is { } owner)
      return owner.ExecutionId == executionId && !owner.HasInterruptIntent ? StopAction.Interrupt : null;
    return snapshot.Pauses is { Count: > 0 } ? StopAction.EndPaused : null;
  }

  // The root and all live descendants are guarded for the decision and cancellation signals.
  internal StopReceipt StopTree(Guid executionId, SessionBase[] tree, StopAction? expectedAction, Guid? expectedResumeOperationId,
      Guid? expectedInterruptId) {
    ThrowIfClosed();
    return executionController.StopTree(executionId, tree, expectedAction, expectedResumeOperationId,
        allowsInterruption: IsPrimary && AllowsInterruption, expectedInterruptId: expectedInterruptId);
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

  // The execution's ownership join includes its tools, subagents and cancellation callbacks.
  // Keep the session guard through checkpoint, release and handoff to avoid a new owner racing Stop.
  internal (TaskCompletionSource? Start, Exception? StartFailure) FinishInterruptDrain(SessionExecution execution) {
    WorkingTimeCheckpoint? checkpoint = execution.WorkingTime?.Finish();
    var (removed, hasPendingResume) = WriteToStore(() => store.SessionExecutions.FinishInterrupt(execution.Identity, checkpoint));
    Questions.FinishExecution(failedConversation: false);
    executionController.ReleaseExecution(execution, interrupted: true);
    notifications.ClearToolDrafts();
    completionPending = false;
    TaskCompletionSource? start = null;
    if (hasPendingResume && IsPrimary && CanStartWork)
      start = DecideInputAdmission(open => open ? ApplyPendingInterruptResume(execution.Identity) : null);
    if (start is not null)
      pauses = []; // Applying Resume removed the durable pause for the tree.
    else
      Questions.FailUndeliveredNonWaking();
    try {
      status.Update(store.Snapshots.ReadPersisted(Id), CurrentExecution);
      if (start is null)
        pauses = store.Pauses.ReadNotices(Id);
      PublishChange(transcriptRemoved: removed);
      return (start, null);
    } catch (Exception failure) when (start is not null) {
      // Route the failure to the replacement after unlocking so it can fence
      // without sending. The released execution must not handle it as its own fault.
      return (start, failure);
    }
  }

  private TaskCompletionSource? ApplyPendingInterruptResume(ExecutionIdentity run) {
    var (operationId, recovery) = WriteToStore(() => store.Pauses.ApplyPendingResume(run));
    return recovery is null ? null : RestoreExecutionAfterUnlock(recovery, operationId);
  }

  private bool CanResume(SessionSnapshot snapshot, InterruptControl? interrupt) {
    if (!IsPrimary || !CanStartWork || snapshot.AdmissionFenced || snapshot.UnsettledExecutionId is null)
      return false;
    return interrupt is { } checkpoint ? checkpoint.PendingResumeOperationId is null : pauses.Length != 0 && !snapshot.StopRequested;
  }

  // Caller holds the session lock and a user command has committed resume for the tree.
  internal TaskCompletionSource RestoreExecutionAfterUnlock(RecoveredExecution recovery, Guid? resumeOperationId = null) =>
      StartExecutionAfterUnlock(recovery.Id, recovery.Selection, recovery.Compaction, recovering: true, resumeOperationId: resumeOperationId);

  // Caller holds the session lock; no execution owner exists to publish this settlement.
  internal void PublishColdStop(Guid executionId) {
    InvalidatePromptQueueEntries();
    manualCompaction.Invalidate("Queued compaction skipped because the paused execution ended.");
    status.Settled(new(executionId, ExecutionOutcome.Cancelled));
    inputs.SetQueueHold(store.UserMessages.Operations.ReadQueueHold(Id));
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
