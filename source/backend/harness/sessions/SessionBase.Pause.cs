using Urd.Core.Concurrency;
using Urd.Core.Context;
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

  internal ValueTask<AsyncLock.Lease> LockAsync() => sessionLock.AcquireAsync();

  // The root and all live descendants are guarded for the decision and cancellation signals.
  internal StopReceipt StopTree(Guid executionId, SessionBase[] tree) {
    ThrowIfClosed();
    if (CurrentExecution is not { } current || current.ExecutionId != executionId)
      return activeExecution.RequestTerminalStop(executionId);
    if (current.InterruptDrainFailed)
      return new(executionId, StopStatus.Unavailable);
    if (current.IsDrainingInterrupt || (Kind == SessionKind.Primary && !current.IsStopping && !needsAttention
        && !messageEditing.IsEditing && InterruptTree(current, tree, shuttingDown: false)))
      return new(executionId, StopStatus.Requested);

    try {
      return activeExecution.RequestTerminalStop(executionId);
    } finally {
      SignalTreeStop(tree.Skip(1));
    }
  }

  internal void InterruptTreeForShutdown(SessionBase[] tree) {
    if (CurrentExecution is { IsStopping: false } current && !needsAttention && !messageEditing.IsEditing)
      InterruptTree(current, tree, shuttingDown: true);
  }

  private static void SignalTreeStop(IEnumerable<SessionBase> tree) {
    foreach (SessionBase session in tree) {
      if (session.CurrentExecution is { } owned)
        _ = owned.StopAsync();
    }
  }

  private bool InterruptTree(SessionExecutionDriver current, SessionBase[] tree, bool shuttingDown) {
    HashSet<Guid>? preserved;
    try {
      preserved = WriteToStore(() => store.Executions.RequestInterrupt(current.Identity, shuttingDown));
    } catch {
      // As with terminal Stop, a failed intent write must not prevent local cancellation.
      SignalTreeStop(tree);
      throw;
    }
    if (preserved is null)
      return false;

    foreach (SessionBase session in tree) {
      if (session.CurrentExecution is { } owned && preserved.Contains(owned.ExecutionId)) {
        owned.BeginInterruptDrain();
        _ = owned.StopAsync();
      }
    }
    foreach (SessionBase session in tree)
      session.RefreshPauses();
    return true;
  }

  // Cancellation has drained, including pending subagent calls. Only now can Send or Continue
  // acquire a new driver for the same execution, or Stop durably end the saved tree.
  internal void FinishInterruptDrain(SessionExecutionDriver execution) {
    bool removed = WriteToStore(() => store.Executions.FinishInterrupt(execution.Identity));
    Questions.FinishExecution(failedConversation: false);
    execution.Release();
    activeExecution.ReleaseInterruptedDriver(execution.ExecutionId);
    notifications.ClearToolDrafts();
    completionPending = false;
    status.Update(store.Snapshots.ReadPersisted(Id), execution: null);
    pauses = store.Pauses.ReadNotices(Id);
    PublishChange(transcriptRemoved: removed);
  }

  private bool CanResume(SessionSnapshot snapshot) => Kind == SessionKind.Primary && CanStartWork
      && pauses.Length != 0 && !snapshot.AdmissionFenced && !snapshot.StopRequested && snapshot.UnsettledExecutionId is not null;

  // Caller holds the session lock and a user command has committed resume for the tree.
  internal TaskCompletionSource RestoreExecutionAfterUnlock(RecoveredExecution recovery) =>
      StartExecutionAfterUnlock(recovery.Id, recovery.Selection, recovery.Compaction, recovering: true);

  // Caller holds the session lock; no execution owner exists to publish this settlement.
  internal void PublishColdStop(Guid executionId) {
    manualCompaction.Invalidate("Queued compaction skipped because the paused execution ended.");
    status.Settled(new(executionId, ExecutionOutcome.Cancelled));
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
