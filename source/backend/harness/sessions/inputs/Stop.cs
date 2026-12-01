using Urd.Core.Execution;

namespace Urd.Core.Sessions;

// Current Stop status; acknowledgement does not imply that owned cleanup has finished.
public sealed record StopReceipt(Guid ExecutionId, StopStatus Status, ExecutionOutcome? Outcome = null,
    StopAction? Action = null, Guid? InterruptId = null);

public enum StopAction { Interrupt, EndPaused }

public enum StopStatus {
  Requested,
  Settled,
  NotFound,
  Unavailable,
  Stale
}
