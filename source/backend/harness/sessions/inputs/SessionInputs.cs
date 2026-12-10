using System.Diagnostics;
using Urd.Core.Concurrency;
using Urd.Core.Context;
using Urd.Core.Execution;
using Urd.Core.Providers;
using Urd.Core.Storage;

namespace Urd.Core.Sessions;

// Admits session inputs and reads their delivery receipts.
internal sealed class SessionInputs(SessionBase session, UrdStore store, AsyncLock sessionLock) {
  private bool hasWaitingPrompts = session.Kind == SessionKind.Primary && store.PromptQueue.HasWaiting(session.Id);
  private bool promptDispatchScheduled;

  internal Task<PromptQueueView> ReadPromptQueueAsync(CancellationToken cancellation) => session.ReadUnderLockAsync(() => {
    session.ThrowIfClosed();
    return new PromptQueueView(session.Id, store.PromptQueue.ReadEntries(session.Id),
        session.IsInterrupted || session.CurrentExecution is { IsDrainingInterrupt: true });
  }, cancellation);

  internal Task<PromptQueueReceipt?> ReadPromptQueueReceiptAsync(Guid submissionId, CancellationToken cancellation) =>
      session.ReadUnderLockAsync(() => store.PromptQueue.ReadReceipt(session.Id, submissionId), cancellation);

  internal async Task<PromptQueueReceipt> QueuePromptAsync(UserMessageSubmission submission) {
    ArgumentNullException.ThrowIfNull(submission);
    submission = submission with { ImageIds = submission.ImageIds is { Count: > 0 } ids
        ? Array.AsReadOnly(ids.ToArray()) : null };
    using var held = await sessionLock.AcquireAsync();
    session.ThrowIfClosed();
    PromptQueueReceipt receipt = session.WriteToStore(() => session.DecideInputAdmission(open => {
      if (!open)
        throw new InvalidOperationException("The session manager is shutting down.");
      return store.PromptQueue.Enqueue(session.Id, submission);
    }));
    if (receipt.Status == PromptQueueStatus.Queued) {
      hasWaitingPrompts = true;
      session.PublishChange();
    }
    return receipt;
  }

  internal async Task ClearPromptQueueAsync(Guid? submissionId) {
    using var held = await sessionLock.AcquireAsync();
    session.ThrowIfClosed();
    if (session.WriteToStore(() => store.PromptQueue.Clear(session.Id, submissionId)) == 0)
      return;
    hasWaitingPrompts = store.PromptQueue.HasWaiting(session.Id);
    if (session.CurrentExecution is { IsStopping: false } current)
      current.Wake();
    session.PublishChange();
  }

  internal async Task OpenPromptQueueAsync() {
    using var held = await sessionLock.AcquireAsync();
    SchedulePromptDispatch();
  }

  // Settlement can return still-unclaimed work from the execution to the chat.
  internal void RefreshWaitingPrompts() {
    if (session.Kind == SessionKind.Primary)
      hasWaitingPrompts = store.PromptQueue.HasWaiting(session.Id);
  }

  // Session changes are the wakeup: a delivery may free room, an edit may finish, or the user
  // may release an interrupted run. There is no retry timer and no automatic interrupt resume.
  internal void SchedulePromptDispatch() {
    if (!hasWaitingPrompts || promptDispatchScheduled || !CanDispatchPrompts)
      return;
    promptDispatchScheduled = true;
    _ = DispatchPromptsAsync();
  }

  // A fast run must not settle before an eligible steering prompt waiting in the queue.
  internal void AdmitPromptsBeforeClaim() {
    if (!hasWaitingPrompts || !CanDispatchPrompts || session.CurrentExecution is not { } current)
      return;
    var result = session.WriteToStore(() => session.DecideInputAdmission(open => open
        ? store.PromptQueue.Admit(session.Id, session.HistoryRevision, current.ExecutionId)
        : (null, false, true)));
    hasWaitingPrompts = result.More;
  }

  private bool CanDispatchPrompts => session.CanStartWork && !session.IsInterrupted
      && session.CurrentExecution is not ({ IsStopping: true } or { IsManualCompaction: true });

  private async Task DispatchPromptsAsync() {
    TaskCompletionSource? start = null;
    bool promoted = false;
    try {
      using (await sessionLock.AcquireAsync()) {
        try {
          if (!hasWaitingPrompts || !CanDispatchPrompts)
            return;
          SessionExecutionDriver? current = session.CurrentExecution;
          var (admission, _, resumed, recovery) = session.WriteToStore(() => session.DecideInputAdmission(open =>
            store.Pauses.Admit(session.Id, current is not null, (transaction, cold, _) => {
              var result = open ? store.PromptQueue.Admit(transaction, session.Id, session.HistoryRevision,
                  current?.ExecutionId ?? cold?.Id) : (null, false, true);
              return (result, result.First is not null);
            })));
          hasWaitingPrompts = admission.More;
          if (admission.First is not { } first)
            return;
          promoted = admission.Promoted;
          session.MarkAcceptedInput();
          if (recovery is not null)
            start = session.RestoreExecutionAfterUnlock(recovery);
          else if (current is null)
            start = session.StartExecutionAfterUnlock(first.ExecutionId!.Value, first.Submission.LlmSelection!);
          else
            current.Wake();
          if (resumed)
            session.RefreshPauses();
          else
            session.PublishChange();
        } catch (Exception failure) {
          // Do not guess whether an admission committed if storage or driver registration fails.
          Trace.TraceError("Queued prompt dispatch failed for session {0}: {1}", session.Id, failure);
          session.MarkNeedsAttention();
        } finally {
          promptDispatchScheduled = false;
        }
      }
    } finally {
      // A registered driver owns this run even if publishing the change failed.
      start?.TrySetResult();
    }
    if (promoted)
      session.NotifyDiscovery();
  }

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
    try {
      using (await sessionLock.AcquireAsync()) {
        session.ThrowIfClosed();
        SessionExecutionDriver? current = session.CurrentExecution;
        bool draining = current?.IsDrainingInterrupt == true;
        var (admission, _, resumed, recovery) = session.WriteToStore(() => session.DecideInputAdmission(open => store.Pauses.Admit(session.Id,
            current is not null, (transaction, cold, paused) => {
              Guid? resumable = paused && (current?.IsStopping != true || draining) ? current?.ExecutionId ?? cold?.Id : null;
              InterruptControl? interrupt = resumable is { } run && session.IsInterrupted
                  ? store.Pauses.ReadInterrupt(transaction, new(session.Id, run, session.HistoryRevision)) : null;
              var decision = store.Continuations.Start(transaction, session.Id, session.HistoryRevision, submission,
                  open && session.CanStartWork && (current is null || resumable is not null), resumable, new(interrupt, draining));
              return (decision, decision?.New == true && !draining);
            })));
        if (admission is null)
          return null;

        receipt = admission.Value.Receipt;
        if (admission.Value.New) {
          if (recovery is not null)
            executionStart = session.RestoreExecutionAfterUnlock(recovery, receipt.OperationId);
          else if (!resumed && !draining)
            executionStart = session.StartExecutionAfterUnlock(receipt.ExecutionId, submission.LlmSelection!);
          if (resumed)
            session.RefreshPauses();
          else
            session.PublishChange();
        }
      }
    } catch (Exception failure) when (executionStart is not null) {
      // The replacement must fence on this failure, but only after releasing the session lock.
      executionStart.SetException(failure);
      throw;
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
                    open && session.IsAcceptingWork && !session.IsInterrupted
                        && session.CurrentExecution?.IsDrainingInterrupt != true,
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
