using Urd.Core.Compaction;
using Urd.Core.Concurrency;
using Urd.Core.Execution;
using Urd.Core.Storage;

namespace Urd.Core.Sessions;

// Admits manual compaction and reads its receipts. All queue access holds the session lock.
internal sealed class ManualCompaction(SessionBase session, UrdStore store, AsyncLock sessionLock) {
  private ManualCompactionRequest? queued;
  private (ManualCompactionRequest Request, CompactionReceipt Receipt, bool CancelledByUser)? discarded;

  internal Guid? QueuedId => queued?.OperationId;

  internal async Task<CompactionReceipt?> CompactAsync(ManualCompactionRequest submission) {
    ArgumentNullException.ThrowIfNull(submission);
    if (submission.OperationId == Guid.Empty || submission.ExpectedHistoryRevision < 0
        || submission.LlmSelection is null || submission.Focus?.Length > 8192)
      throw new ArgumentException("Compaction requires an operation ID, revision, selection and bounded focus.", nameof(submission));
    submission.LlmSelection.Validate();
    TaskCompletionSource? executionStart = null;
    CompactionReceipt? receipt;
    using (await sessionLock.AcquireAsync()) {
      session.ThrowIfClosed();
      if (queued?.OperationId == submission.OperationId) {
        ValidateRetry(queued, submission);
        return new(submission.OperationId, null, Queued: true);
      }
      if (discarded is { } prior && prior.Request.OperationId == submission.OperationId) {
        ValidateRetry(prior.Request, submission);
        return prior.Receipt;
      }
      // Check durable retries and conflicting operation IDs before considering a new request.
      var retained = session.WriteToStore(() => store.Compactions.Start(session.Id, submission, false));
      if (retained is not null)
        return retained.Value.Receipt;
      if (queued is not null || submission.ExpectedHistoryRevision != session.HistoryRevision
          || session.CompactionUnavailableReason() is not null)
        return null;
      if (session.CurrentExecution is not null) {
        session.WriteToStore(() => store.Compactions.ReserveQueuedOperation(submission.OperationId));
        queued = submission;
        session.PublishChange();
        return new(submission.OperationId, null, Queued: true);
      }
      var admission = session.WriteToStore(() => store.Compactions.Start(session.Id, submission, true));
      if (admission is null)
        return null;
      receipt = admission.Value.Receipt;
      if (admission.Value.New) {
        executionStart = session.StartExecutionAfterUnlock(submission.OperationId, submission.LlmSelection, submission);
        session.PublishChange();
      }
    }
    executionStart?.SetResult();
    return receipt;
  }

  internal Task<CompactionReceipt?> ReadReceiptAsync(Guid operationId, CancellationToken cancellation = default) =>
      session.ReadUnderLockAsync(() => {
        if (queued?.OperationId == operationId)
          return new CompactionReceipt(operationId, null, Queued: true);
        if (discarded is { } prior && prior.Receipt.ExecutionId == operationId)
          return prior.Receipt;
        return store.Compactions.ReadReceipt(session.Id, operationId);
      }, cancellation);

  internal async Task<CompactionReceipt?> CancelQueuedAsync(Guid operationId) {
    if (operationId == Guid.Empty)
      throw new ArgumentException("Compaction requires an operation ID.", nameof(operationId));
    using var _ = await sessionLock.AcquireAsync();
    session.ThrowIfClosed();
    if (queued?.OperationId == operationId) {
      Invalidate("Queued compaction cancelled by user.", cancelledByUser: true);
      session.PublishChange();
      return discarded!.Value.Receipt;
    }
    return discarded is { CancelledByUser: true } prior && prior.Request.OperationId == operationId
        ? prior.Receipt : null;
  }

  internal void Invalidate(string reason, bool cancelledByUser = false) {
    if (queued is not { } request)
      return;
    // Keep the latest invalidation and its reservation until the receipt is no longer readable.
    if (discarded is { } prior)
      store.Compactions.ReleaseQueuedOperation(prior.Request.OperationId);
    discarded = (request, new(request.OperationId, ExecutionOutcome.Cancelled, reason), cancelledByUser);
    queued = null;
  }

  internal void ClearQueueReceipts() {
    if (queued is { } pending)
      store.Compactions.ReleaseQueuedOperation(pending.OperationId);
    if (discarded is { } prior)
      store.Compactions.ReleaseQueuedOperation(prior.Request.OperationId);
    queued = null;
    discarded = null;
  }

  private static void ValidateRetry(ManualCompactionRequest original, ManualCompactionRequest retry) {
    if (original.ExpectedHistoryRevision != retry.ExpectedHistoryRevision || original.Focus != retry.Focus
        || !LlmSelectionJson.SameOperation(original.LlmSelection, retry.LlmSelection))
      throw new UserMessageConflictException(retry.OperationId);
  }

  // Called after the previous execution and any waking question have settled.
  internal TaskCompletionSource? StartQueued() {
    if (queued is null || !session.CanStartWork || session.CurrentExecution is not null)
      return null;
    ManualCompactionRequest request = queued;
    if (request.ExpectedHistoryRevision != session.HistoryRevision) {
      Invalidate("Queued compaction skipped because history changed.");
      session.PublishChange();
      return null;
    }
    string? skipReason = session.CompactionHistoryReason(session.ReadCurrentSnapshot());
    var admission = session.WriteToStore(() => store.Compactions.StartQueued(session.Id, request));
    if (admission is null)
      return null;
    queued = null;
    TaskCompletionSource? start = admission.Value.New
        ? session.StartExecutionAfterUnlock(request.OperationId, request.LlmSelection, request, compactionSkipReason: skipReason) : null;
    session.PublishChange();
    return start;
  }
}
