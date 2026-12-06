using Urd.Core.Concurrency;
using Urd.Core.Context;
using Urd.Core.Execution;
using Urd.Core.Providers;
using Urd.Core.Storage;

namespace Urd.Core.Sessions;

// Admits session inputs and reads their delivery receipts.
internal sealed class SessionInputs(SessionBase session, UrdStore store, AsyncLock sessionLock) {
  internal Task<UserMessageReceipt?> ReadUserMessageReceiptAsync(Guid submissionId, CancellationToken cancellation = default) =>
      session.ReadUnderLockAsync(() => store.UserMessages.ReadReceipt(session.Id, submissionId), cancellation);

  internal async Task<UserMessagePresentation?> ReadUserMessagePresentationAsync(Guid submissionId, CancellationToken cancellation) {
    var source = await session.ReadUnderLockAsync(
        () => store.UserMessages.ReadPresentationSource(session.Id, submissionId, UserMessagePresentation.MaxSourceBytes),
        cancellation);
    return source is { } input ? UserMessagePresentation.Create(submissionId, input.Text, input.Images, cancellation) : null;
  }

  internal async Task<ContinuationReceipt?> ReadContinuationReceiptAsync(Guid operationId,
      CancellationToken cancellation = default) {
    if (operationId == Guid.Empty)
      throw new ArgumentException("An operation ID is required.", nameof(operationId));
    return await session.ReadUnderLockAsync(() => store.Continuations.ReadReceipt(session.Id, operationId), cancellation);
  }

  internal Task<NotSentPage> ReadNotSentInputsAsync(string? cursor = null, CancellationToken cancellation = default) =>
      session.ReadUnderLockAsync(() => store.NotSentInputs.Read(session.Id, cursor), cancellation);

  internal async Task<bool> RemovePendingInputAsync(Guid executionId, Guid submissionId) {
    if (executionId == Guid.Empty || submissionId == Guid.Empty)
      throw new ArgumentException("Execution and submission identities are required.");

    using var _ = await sessionLock.AcquireAsync();
    if (!session.CanStartWork || session.CurrentExecution is not { } current
        || current.Identity.HistoryRevision != session.HistoryRevision
        || current.IsStopping)
      return false;

    SessionSnapshot snapshot = session.ReadCurrentSnapshot();
    if (snapshot.AdmissionFenced || snapshot.StopRequested || snapshot.UnsettledExecutionId != current.ExecutionId
        || executionId != (snapshot.QueuedInputExecutionId ?? current.ExecutionId))
      return false;

    bool removed = session.WriteToStore(() => store.Executions.RemovePendingInput(current.Identity, executionId, submissionId));
    if (removed) {
      current.Wake();
      session.PublishChange();
    }
    return removed;
  }

  internal async Task<ContinuationReceipt?> AdmitContinuationAsync(ContinuationSubmission submission) {
    ArgumentNullException.ThrowIfNull(submission);
    TaskCompletionSource? executionStart = null;
    ContinuationReceipt? receipt;
    using (await sessionLock.AcquireAsync()) {
      session.ThrowIfClosed();
      var (admission, _, resumed, recovery) = session.WriteToStore(() => session.DecideInputAdmission(open => store.Pauses.Admit(session.Id,
          session.CurrentExecution is not null, (transaction, cold, paused) => {
            SessionExecutionDriver? current = session.CurrentExecution;
            Guid? resumable = paused && current?.IsStopping != true ? current?.ExecutionId ?? cold?.Id : null;
            var decision = store.Continuations.Start(transaction, session.Id, session.HistoryRevision, submission,
                open && session.CanStartWork && (current is null || resumable is not null), resumable);
            return (decision, decision?.New == true);
          })));
      if (admission is null)
        return null;

      receipt = admission.Value.Receipt;
      if (admission.Value.New) {
        if (recovery is not null)
          executionStart = session.RestoreExecutionAfterUnlock(recovery);
        else if (!resumed)
          executionStart = session.StartExecutionAfterUnlock(receipt.ExecutionId, submission.LlmSelection!);
        if (resumed)
          session.RefreshPauses();
        else
          session.PublishChange();
      }
    }

    executionStart?.SetResult();
    return receipt;
  }

  internal async Task<UserMessageReceipt> AdmitUserMessageAsync(UserMessageSubmission submission) {
    ArgumentNullException.ThrowIfNull(submission);
    submission = submission with { ImageIds = submission.ImageIds is { Count: > 0 } ids
        ? Array.AsReadOnly(ids.ToArray()) : null };
    // A new execution starts only after the lock is released.
    TaskCompletionSource? executionStart = null;
    UserMessageReceipt receipt;
    bool promoted;
    using (await sessionLock.AcquireAsync()) {
      session.ThrowIfClosed();
      ((receipt, promoted), bool newlyAccepted, bool resumed, var recovery) = session.WriteToStore(() =>
          session.DecideInputAdmission(open => store.Pauses.Admit(session.Id,
              session.CurrentExecution is not null, (transaction, cold, _) => {
                var decision = store.UserMessages.Submit(transaction, session.Id, session.HistoryRevision, submission,
                    open && session.IsAcceptingWork && session.CurrentExecution?.IsDrainingInterrupt != true,
                    Guid.NewGuid(), session.CurrentExecution?.ExecutionId ?? cold?.Id);
                return ((decision.Receipt, decision.Promoted), decision.NewlyAccepted);
              })));
      if (receipt.Acceptance == MessageAcceptance.Accepted)
        session.MarkAcceptedInput();

      // Steering wakes the owned execution; a prompt queued behind compaction waits for settlement.
      if (newlyAccepted) {
        if (recovery is not null)
          executionStart = session.RestoreExecutionAfterUnlock(recovery);
        else if (session.CurrentExecution is null)
          executionStart = session.StartExecutionAfterUnlock(receipt.ExecutionId!.Value, receipt.Submission.LlmSelection!);
        else if (session.CurrentExecution.ExecutionId == receipt.ExecutionId)
          session.CurrentExecution.Wake();
        if (resumed)
          session.RefreshPauses();
        else
          session.PublishChange();
      }
    }

    executionStart?.SetResult();
    // Notify outside the guard after releasing the driver: a discovery subscriber can reenter Core.
    if (promoted)
      session.NotifyDiscovery();
    return receipt;
  }

  // Give the quote and the task one admission, so they share the child's first request.
  internal async Task<Guid> AdmitAssignmentAsync(string task, SubagentContextInput? context,
      LlmSelection selection, Guid parentSessionId) {
    TaskCompletionSource executionStart;
    Guid executionId;
    using (await sessionLock.AcquireAsync()) {
      executionId = session.WriteToStore(() => store.UserMessages.AdmitAssignment(
          session.Id, session.HistoryRevision, task, context, selection, parentSessionId, session.IsAcceptingWork));
      store.PublishChildSummaryChange(parentSessionId);
      session.MarkAcceptedInput();
      executionStart = session.StartExecutionAfterUnlock(executionId, selection);
      session.PublishChange();
    }

    executionStart.SetResult();
    return executionId;
  }
}
