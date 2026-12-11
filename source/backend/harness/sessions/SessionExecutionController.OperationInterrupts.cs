using Urd.Core.Storage;

namespace Urd.Core.Sessions;

internal sealed partial class SessionExecutionController {
  internal OperationInterruptReceipt InterruptOperation(SessionOperation operation, SessionBase[] tree, bool allowsInterruption) {
    SessionOperationStorage operations = store.UserMessages.Operations;
    if (operations.ReadInterrupt(session.Id, operation) is { } retained)
      return retained;
    if (operation.Kind == SessionOperationKind.QueueResume)
      return InterruptQueueRelease(operation, tree, allowsInterruption);
    if (operations.ReadExecution(session.Id, operation) is { } target)
      return InterruptAdmittedOperation(operation, target, tree, allowsInterruption);
    return operation.Kind switch {
      SessionOperationKind.Message => SaveUnstartedInterrupt(operation,
          previouslyDecided: store.UserMessages.HasReceipt(session.Id, operation.Id)),
      SessionOperationKind.Continuation => SaveUnstartedInterrupt(operation, previouslyDecided: false),
      SessionOperationKind.Prompt => InterruptUndispatchedPrompt(operation),
      _ => throw new ArgumentOutOfRangeException(nameof(operation))
    };
  }

  private OperationInterruptReceipt InterruptAdmittedOperation(SessionOperation operation, OperationExecution target,
      SessionBase[] tree, bool allowsInterruption) {
    if (!IsCurrent(target.Id)) {
      // A legacy Send can have its own saved execution behind a manual compaction. Prevent
      // this run from being handed off without cancelling the unrelated compaction owner.
      if (operation.Kind == SessionOperationKind.Message && target.Generation is null && session.WriteToStore(() =>
          store.UserMessages.Operations.PreventCompactionHandoff(session.Id, operation, target.Id)) is { } prevented) {
        session.PublishChange();
        return prevented;
      }
      return SaveUnstartedInterrupt(operation, previouslyDecided: true);
    }
    StopReceipt stopped = StopTree(target.Id, tree, StopAction.Interrupt, target.Generation, allowsInterruption, operation);
    return stopped.Status switch {
      StopStatus.Requested => new(operation.Id, OperationInterruptStatus.Requested, target.Id, stopped.InterruptId),
      StopStatus.Unavailable => throw new OperationInterruptUnavailableException(),
      _ => SaveUnstartedInterrupt(operation, previouslyDecided: true)
    };
  }

  private OperationInterruptReceipt InterruptUndispatchedPrompt(SessionOperation operation) {
    PromptQueueReceipt? receipt = store.PromptQueue.ReadReceipt(session.Id, operation.Id);
    if (receipt?.Status is PromptQueueStatus.Removed or PromptQueueStatus.Dispatched)
      return SaveUnstartedInterrupt(operation, previouslyDecided: true);
    if (session.IsInterrupted || Current is { IsDrainingInterrupt: true }) {
      // An existing queued entry is already protected by this execution checkpoint.
      if (receipt is not null)
        return SaveUnstartedInterrupt(operation, previouslyDecided: true);
      var snapshot = session.ReadCurrentSnapshot();
      if (snapshot.UnsettledExecutionId is { } run &&
          store.Pauses.ReadInterrupt(new(session.Id, run, snapshot.HistoryRevision)) is { } interrupt)
        return session.WriteToStore(() => store.UserMessages.Operations.SaveInterrupt(session.Id, operation,
            OperationInterruptStatus.Requested, interruptId: interrupt.Id));
    }
    return HoldPromptQueue(operation);
  }

  internal Guid? ReadInterruptibleQueueResume(bool allowsInterruption) {
    if (session.IsInterrupted)
      return null;
    var owner = allowsInterruption && Current is { IsStopping: false } ? Current : null;
    return store.UserMessages.Operations.ReadInterruptibleQueueResume(session.Id, owner?.ExecutionId, owner?.ResumeOperationId);
  }

  private OperationInterruptReceipt InterruptQueueRelease(SessionOperation operation, SessionBase[] tree, bool allowsInterruption) {
    SessionOperationStorage operations = store.UserMessages.Operations;
    if (operations.ReadQueueResume(session.Id, operation.Id) is null)
      return SaveUnstartedInterrupt(operation, previouslyDecided: false);
    if (ReadInterruptibleQueueResume(allowsInterruption) != operation.Id)
      return SaveUnstartedInterrupt(operation, previouslyDecided: true);
    return operations.ReadExecution(session.Id, operation) is { } target
        ? InterruptAdmittedOperation(operation, target, tree, allowsInterruption)
        : HoldPromptQueue(operation);
  }

  private OperationInterruptReceipt HoldPromptQueue(SessionOperation operation) {
    var held = session.WriteToStore(() => store.UserMessages.Operations.HoldQueue(session.Id, operation));
    session.PublishPromptQueueHold(held.InterruptId);
    return held;
  }

  private OperationInterruptReceipt SaveUnstartedInterrupt(SessionOperation operation, bool previouslyDecided) =>
      session.WriteToStore(() => store.UserMessages.Operations.SaveInterrupt(session.Id, operation,
          previouslyDecided ? OperationInterruptStatus.Stale : OperationInterruptStatus.Prevented));
}
