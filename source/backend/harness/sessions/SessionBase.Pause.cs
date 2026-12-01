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
        WriteToStore(() => store.Pauses.Release(wait, CurrentExecution?.IsSuspending == true));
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

  internal async Task PreparePausedShutdownAsync(HashSet<Guid> preservedRuns) {
    using var _ = await sessionLock.AcquireAsync();
    if (CurrentExecution is { IsStopping: false } current && preservedRuns.Contains(current.ExecutionId))
      current.PrepareSuspend();
  }

  private bool CanResume(SessionSnapshot snapshot) => Kind == SessionKind.Primary && CanStartWork
      && pauses.Length != 0 && !snapshot.AdmissionFenced && !snapshot.StopRequested && snapshot.UnsettledExecutionId is not null;

  // Caller holds the session lock and a user command has committed resume for the tree.
  internal TaskCompletionSource RestoreExecutionAfterUnlock(RecoveredExecution recovery) =>
      StartExecutionAfterUnlock(recovery.Id, recovery.Selection, recovery.Compaction, recovering: true);

  // Caller holds the session lock; no execution owner exists to publish this settlement.
  internal void PublishColdStop(Guid executionId) {
    status.Settled(new(executionId, ExecutionOutcome.Cancelled));
    RefreshPauses();
  }

  internal async Task<SubagentSession?> WithRecoveredChildAdmissionAsync(ExecutionIdentity? owner,
      Func<Task<SubagentSession?>> admit, CancellationToken cancellation) {
    using var _ = await sessionLock.AcquireAsync(cancellation);
    if (CurrentExecution is { IsStopping: true } or { IsSuspending: true })
      return null;
    if (!CanStartWork || CurrentExecution is not { } current || owner is { } expected && current.Identity != expected)
      throw new InvalidOperationException("The owning execution cannot admit the recovered delegation.");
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
