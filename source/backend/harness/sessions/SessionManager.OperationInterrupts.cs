namespace Urd.Core.Sessions;

public sealed partial class SessionManager {
  internal Task<OperationInterruptReceipt> InterruptOperationAsync(SessionBase root, SessionOperation operation) =>
      registry.WithTreeAsync(root, tree => root.InterruptOperation(operation, tree));
}
