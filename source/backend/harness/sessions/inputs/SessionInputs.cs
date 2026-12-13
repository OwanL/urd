using Urd.Core.Concurrency;
using Urd.Core.Context;
using Urd.Core.Execution;
using Urd.Core.Providers;
using Urd.Core.Storage;

namespace Urd.Core.Sessions;

// Admits session inputs, collects pending work for requests and reads delivery receipts.
internal sealed class SessionInputs(SessionBase session, UrdStore store, AsyncLock sessionLock, AgentQuestions? agentQuestions) {
  private bool hasWaitingPrompts = session.Kind == SessionKind.Primary && store.PromptQueue.HasWaiting(session.Id);
  private bool promptDispatchScheduled;
  private bool queueMayHaveEntries = session.Kind == SessionKind.Primary;
  private bool lastQueueHeld;
  internal long PromptQueueVersion { get; private set; }
  internal Guid? QueueInterruptId { get; private set; } = session.Kind == SessionKind.Primary
      ? store.UserMessages.Operations.ReadQueueHold(session.Id) : null;

  // Caller holds the session lock; the queue-control write has committed.
  internal void SetQueueHold(Guid? interruptId) => QueueInterruptId = interruptId;

  private bool IsQueueHeld => QueueInterruptId is not null || session.IsInterrupted
      || session.CurrentExecution is { IsDrainingInterrupt: true };

  // Caller holds the session lock. Track the projected hold, including an empty queue.
  internal void ObservePromptQueueHold() {
    bool held = IsQueueHeld;
    if (session.Kind != SessionKind.Primary || held == lastQueueHeld)
      return;
    lastQueueHeld = held;
    PromptQueueVersion++;
  }

  // Admission and requeue preserve membership. Only enqueue can add to a known-empty list.
  // Invalidate on operations that can retire visible entries without rereading SQLite on every snapshot.
  internal void InvalidatePromptQueueEntries() {
    if (queueMayHaveEntries)
      PromptQueueVersion++;
  }

  internal Task<PromptQueueView> ReadPromptQueueAsync(CancellationToken cancellation) => session.ReadUnderLockAsync(() => {
    session.ThrowIfClosed();
    var entries = store.PromptQueue.ReadEntries(session.Id);
    queueMayHaveEntries = entries.Count != 0;
    return new PromptQueueView(session.Id, entries, IsQueueHeld);
  }, cancellation);

  internal Task<PromptQueueReceipt?> ReadPromptQueueReceiptAsync(Guid submissionId, CancellationToken cancellation) =>
      session.ReadUnderLockAsync(() => store.PromptQueue.ReadReceipt(session.Id, submissionId), cancellation);

  internal async Task<PromptQueueReceipt> QueuePromptAsync(UserMessageSubmission submission) {
    ArgumentNullException.ThrowIfNull(submission);
    submission = submission with { ImageIds = submission.ImageIds is { Count: > 0 } ids
        ? Array.AsReadOnly(ids.ToArray()) : null };
    using var held = await sessionLock.AcquireAsync();
    session.ThrowIfClosed();
    var (receipt, inserted) = session.WriteToStore(() => session.DecideInputAdmission(open => {
      if (!open)
        throw new InvalidOperationException("The session manager is shutting down.");
      return store.PromptQueue.Enqueue(session.Id, submission,
          session.IsInterrupted || session.CurrentExecution is { IsDrainingInterrupt: true });
    }));
    if (inserted) {
      queueMayHaveEntries = true;
      PromptQueueVersion++;
    }
    QueueInterruptId = store.UserMessages.Operations.ReadQueueHold(session.Id);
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
    PromptQueueVersion++;
    if (submissionId is null)
      queueMayHaveEntries = false;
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

  // Caller holds the session lock. Only a committed request keeps its question presentation.
  internal ClaimedLlmRequest? CollectPending(ExecutionIdentity identity, Guid requestId, bool hasPendingTools) {
    QuestionPresentation? question = agentQuestions?.Present(session.Id, requestId);
    bool canWake = session.Kind == SessionKind.Primary || hasPendingTools;
    // A child's question may accompany owned work, but cannot replace its final report.
    if (!canWake && question is { Wakes: true })
      question = question with { Wakes = false };

    ClaimedLlmRequest? next = null;
    try {
      // Storage still claims undelivered tool results even after the live calls have finished.
      next = store.SessionExecutions.CreateRequest(identity, requestId, question);
      if (next is null && !canWake)
        agentQuestions?.CloseRecipient(session.Id);
      return next;
    } finally {
      if (next is null && question is not null)
        agentQuestions!.Withdraw(session.Id, question, requestId);
    }
  }

  // A fast run must not settle before an eligible steering prompt waiting in the queue.
  internal void AdmitPromptsBeforeClaim() {
    if (!hasWaitingPrompts || !CanDispatchPrompts || session.CurrentExecution is not { } current)
      return;
    var result = session.WriteToStore(() => session.DecideInputAdmission(open => open
        ? store.PromptQueue.Admit(session.Id, session.HistoryRevision, current.ExecutionId, current.ResumeOperationId)
        : (null, false, true)));
    hasWaitingPrompts = result.More;
  }

  private bool CanDispatchPrompts => session.CanStartWork && QueueInterruptId is null && !session.IsInterrupted
      && session.CurrentExecution is not ({ IsStopping: true } or { IsManualCompaction: true });

  private async Task DispatchPromptsAsync() {
    TaskCompletionSource? start = null;
    Exception? dispatchFailure = null;
    bool promoted = false;
    try {
      using (await sessionLock.AcquireAsync()) {
        PromptDispatchResult admission = default;
        try {
          if (!hasWaitingPrompts || !CanDispatchPrompts)
            return;
          SessionExecution? current = session.CurrentExecution;
          admission = session.WriteToStore(() => session.DecideInputAdmission(open =>
              store.SessionInputs.DispatchPrompts(session.Id, session.HistoryRevision, open,
                  current is null ? null : new(current.ExecutionId, current.ResumeOperationId))));
          hasWaitingPrompts = admission.More;
          if (admission.First is not { } first)
            return;
          session.MarkAcceptedInput();
          if (admission.Recovery is { } recovery)
            start = session.RestoreExecutionAfterUnlock(recovery, admission.ResumeOperationId);
          else if (current is null)
            start = session.StartExecutionAfterUnlock(first.ExecutionId!.Value, first.Submission.LlmSelection!);
          else {
            if (admission.Resumed)
              current.ResumeOperationId = admission.ResumeOperationId;
            current.Wake();
          }
          if (admission.Resumed)
            session.RefreshPauses();
          else
            session.PublishChange();
        } catch (Exception failure) {
          // Do not guess whether an admission committed if storage or execution registration fails.
          dispatchFailure = failure;
          if (start is null)
            session.MarkNeedsAttention();
        } finally {
          promptDispatchScheduled = false;
        }
        promoted = admission.Promoted;
      }
    } finally {
      // Release the exact registration after unlock, before discovery or potentially slow diagnostics.
      try {
        if (dispatchFailure is null)
          start?.SetResult();
        else
          start?.SetException(dispatchFailure);
        if (promoted)
          session.NotifyDiscovery();
      } finally {
        if (dispatchFailure is not null) {
          var disposition = start is null ? DispatchDisposition.FenceSession : DispatchDisposition.FaultRegisteredStart;
          session.ReportDispatchFailure(disposition, dispatchFailure);
        }
      }
    }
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

    bool removed = session.WriteToStore(() => store.SessionExecutions.RemovePendingInput(current.Identity, executionId, submissionId));
    if (removed) {
      InvalidatePromptQueueEntries();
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
        SessionExecution? current = session.CurrentExecution;
        bool draining = current?.IsDrainingInterrupt == true;
        var result = session.WriteToStore(() => session.DecideInputAdmission(open =>
            store.SessionInputs.Continue(session.Id, session.HistoryRevision, submission,
                open ? session.StartAvailability : default, current?.ExecutionId, stopping: current?.IsStopping == true,
                draining: draining, interrupted: session.IsInterrupted)));
        receipt = result.Receipt;
        if (receipt is null)
          return null;

        if (result.NewlyAccepted) {
          if (result.Recovery is { } recovery)
            executionStart = session.RestoreExecutionAfterUnlock(recovery, receipt.OperationId);
          else if (!result.Resumed && !draining)
            executionStart = session.StartExecutionAfterUnlock(receipt.ExecutionId, submission.LlmSelection!);
          else if (result.Resumed && current is not null)
            current.ResumeOperationId = receipt.OperationId;
          if (result.Resumed)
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
    UserMessageResult result;
    try {
      using (await sessionLock.AcquireAsync()) {
        session.ThrowIfClosed();
        SessionExecution? current = session.CurrentExecution;
        result = session.WriteToStore(() => session.DecideInputAdmission(open => {
          bool enabled = open && !session.IsInterrupted && current?.IsDrainingInterrupt != true;
          return store.SessionInputs.SubmitUserMessage(session.Id, session.Kind, session.HistoryRevision, submission,
              enabled ? session.WorkAvailability : default,
              current is null ? null : new(current.ExecutionId, current.ResumeOperationId));
        }));
        UserMessageReceipt receipt = result.Receipt;
        if (receipt.Acceptance == MessageAcceptance.Accepted)
          session.MarkAcceptedInput();

        // Steering wakes the owned execution; a prompt queued behind compaction waits for settlement.
        if (result.NewlyAccepted) {
          if (result.Recovery is { } recovery)
            executionStart = session.RestoreExecutionAfterUnlock(recovery, result.ResumeOperationId);
          else if (current is null)
            executionStart = session.StartExecutionAfterUnlock(receipt.ExecutionId!.Value, receipt.Submission.LlmSelection!);
          else if (current.ExecutionId == receipt.ExecutionId) {
            if (result.Resumed)
              current.ResumeOperationId = result.ResumeOperationId;
            current.Wake();
          }
          if (result.Resumed)
            session.RefreshPauses();
          else
            session.PublishChange();
        }
      }
    } catch (Exception failure) when (executionStart is not null) {
      executionStart.SetException(failure);
      throw;
    }

    executionStart?.SetResult();
    // Notify outside the guard after releasing the execution: a discovery subscriber can reenter Core.
    if (result.Promoted)
      session.NotifyDiscovery();
    return result.Receipt;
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
