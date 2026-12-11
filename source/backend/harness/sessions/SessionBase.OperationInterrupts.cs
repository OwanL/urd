using Urd.Core.Storage;

namespace Urd.Core.Sessions;

public abstract partial class SessionBase {
  internal async Task<OperationInterruptReceipt> InterruptOperationAsync(SessionOperation operation) {
    if (operation.Id == Guid.Empty || !Enum.IsDefined(operation.Kind))
      throw new ArgumentOutOfRangeException(nameof(operation));
    if (!IsPrimary)
      throw new OperationInterruptUnavailableException();
    if (manager is not null)
      return await manager.InterruptOperationAsync(this, operation);
    using var _ = await sessionLock.AcquireAsync();
    return InterruptOperation(operation, [this]);
  }

  internal OperationInterruptReceipt InterruptOperation(SessionOperation operation, SessionBase[] tree) {
    ThrowIfClosed();
    return executionController.InterruptOperation(operation, tree, AllowsInterruption);
  }

  internal async Task<PromptQueueResumeReceipt> ResumePromptQueueAsync(Guid interruptId, Guid operationId) {
    if (interruptId == Guid.Empty || operationId == Guid.Empty)
      throw new ArgumentException("Queue Resume requires checkpoint and operation identities.");
    if (!IsPrimary)
      throw new OperationInterruptUnavailableException();
    using var _ = await sessionLock.AcquireAsync();
    ThrowIfClosed();
    var (receipt, released) = WriteToStore(() => DecideInputAdmission(open => {
      SessionOperationStorage operations = store.UserMessages.Operations;
      if (open && CanStartWork)
        return operations.ReleaseQueue(Id, interruptId, operationId, canRelease: !IsInterrupted);
      if (operations.ReadQueueResume(Id, operationId) is { } retained) {
        if (retained.InterruptId != interruptId)
          throw new UserMessageConflictException(operationId);
        return (retained, false);
      }
      if (!open)
        throw new InvalidOperationException("The session manager is shutting down.");
      throw new OperationInterruptUnavailableException();
    }));
    if (released)
      PublishPromptQueueHold(null);
    return receipt;
  }

  internal Task<PromptQueueResumeReceipt?> ReadPromptQueueResumeAsync(Guid operationId, CancellationToken cancellation) =>
      ReadUnderLockAsync(() => {
        ThrowIfClosed();
        return store.UserMessages.Operations.ReadQueueResume(Id, operationId);
      }, cancellation);

  internal void ClearPromptQueueHold() => inputs.SetQueueHold(null);

  internal void PublishPromptQueueHold(Guid? interruptId) {
    inputs.SetQueueHold(interruptId);
    PublishChange();
  }
}
