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

  // The root and all live descendants are guarded for the decision and cancellation signals.
  internal StopReceipt StopTree(Guid executionId, SessionBase[] tree, StopAction? expectedAction) {
    ThrowIfClosed();
    if (CurrentExecution is not { } current || current.ExecutionId != executionId)
      return StopSavedExecution(executionId, expectedAction);

    if (current.HasInterruptIntent) {
      Guid? interruptId = store.Pauses.ReadInterruptId(current.Identity);
      if (interruptId is null || tree.Any(session => session.CurrentExecution?.InterruptDrainFailed == true)) {
        PublishInterruptRecovery();
        return new(executionId, StopStatus.Unavailable);
      }
      return expectedAction == StopAction.EndPaused ? new(executionId, StopStatus.Stale)
          : new(executionId, StopStatus.Requested, Action: StopAction.Interrupt, InterruptId: interruptId);
    }

    if (IsPrimary && !current.IsStopping && !needsAttention && !messageEditing.IsEditing) {
      bool paused = store.Pauses.ReadNotices(Id).Length != 0;
      StopAction action = paused ? StopAction.EndPaused : StopAction.Interrupt;
      if (expectedAction is not null && expectedAction != action)
        return new(executionId, StopStatus.Stale);
      if (!paused && InterruptTree(current, tree, shuttingDown: false) is { } interruptId)
        return new(executionId, StopStatus.Requested, Action: action, InterruptId: interruptId);
      if (!paused && expectedAction is not null)
        return new(executionId, StopStatus.Stale);
    } else if (expectedAction is not null) {
      return new(executionId, StopStatus.Unavailable);
    }

    try {
      StopReceipt receipt = activeExecution.RequestTerminalStop(executionId);
      return expectedAction == StopAction.EndPaused && receipt.Status == StopStatus.Requested
          ? receipt with { Action = StopAction.EndPaused } : receipt;
    } finally {
      SignalTreeStop(tree.Skip(1));
    }
  }

  private StopReceipt StopSavedExecution(Guid executionId, StopAction? expectedAction) {
    StopReceipt receipt = activeExecution.RequestTerminalStop(executionId,
        allowUnownedCancellation: expectedAction != StopAction.Interrupt);
    return receipt.Status == StopStatus.Requested ? receipt with { Action = StopAction.EndPaused } : receipt;
  }

  private void PublishInterruptRecovery() {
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
    if (CurrentExecution is { IsStopping: false } current && !needsAttention && !messageEditing.IsEditing)
      InterruptTree(current, tree, shuttingDown: true);
  }

  private static void SignalTreeStop(IEnumerable<SessionBase> tree) {
    foreach (SessionBase session in tree) {
      if (session.CurrentExecution is { } owned)
        _ = owned.StopAsync();
    }
  }

  private Guid? InterruptTree(SessionExecutionDriver current, SessionBase[] tree, bool shuttingDown) {
    var interruptId = Guid.NewGuid();
    HashSet<Guid>? preserved;
    try {
      preserved = WriteToStore(() => store.Executions.RequestInterrupt(current.Identity, shuttingDown, interruptId));
    } catch {
      // As with terminal Stop, a failed intent write must not prevent local cancellation.
      SignalTreeStop(tree);
      throw;
    }
    if (preserved is null)
      return null;

    // One owner's cancellation can wake another owner's tool. Close result selection
    // across the tree before signalling any of its callbacks.
    SessionExecutionDriver[] owners = tree.Select(session => session.CurrentExecution)
        .OfType<SessionExecutionDriver>().Where(owner => preserved.Contains(owner.ExecutionId)).ToArray();
    foreach (SessionExecutionDriver owner in owners)
      owner.BeginInterruptDrain();
    foreach (SessionExecutionDriver owner in owners)
      _ = owner.StopAsync();
    foreach (SessionBase session in tree)
      session.RefreshPauses();
    return interruptId;
  }

  // Cancellation has drained, including pending subagent calls. Only now can Send or Continue
  // acquire a new driver for the same execution, or Stop durably end the saved tree.
  internal void FinishInterruptDrain(SessionExecutionDriver execution) {
    WorkingTimeCheckpoint? checkpoint = execution.WorkingTime?.Finish();
    bool removed = WriteToStore(() => store.Executions.FinishInterrupt(execution.Identity, checkpoint));
    Questions.FinishExecution(failedConversation: false);
    execution.Release();
    activeExecution.ReleaseInterruptedDriver(execution.ExecutionId);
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
