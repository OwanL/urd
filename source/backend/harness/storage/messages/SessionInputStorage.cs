using Urd.Core.Context;
using Urd.Core.Sessions;

namespace Urd.Core.Storage;

internal readonly record struct UserMessageResult(UserMessageReceipt Receipt, bool NewlyAccepted, bool Promoted,
    bool Resumed, Guid? ResumeOperationId, RecoveredExecution? Recovery);

internal sealed class SessionInputStorage(UserMessageStorage messages, ExecutionPauseStorage pauses) {
  internal UserMessageResult SubmitUserMessage(Guid sessionId, SessionKind kind, long historyRevision,
      UserMessageSubmission submission, WorkAvailability availability, OperationExecution? current) {
    Guid? generation = null;
    var (decision, newlyAccepted, resumed, recovery) = pauses.Admit(sessionId, current is not null, (transaction, cold, paused) => {
      var operation = new SessionOperation(SessionOperationKind.Message, submission.SubmissionId);
      bool prevented = messages.Operations.IsPrevented(transaction, sessionId, operation);
      Guid? active = current?.Id ?? cold?.Id;
      var result = messages.Submit(transaction, sessionId, historyRevision, submission,
          !prevented && availability.IsAvailable, Guid.NewGuid(), active);
      if (result.NewlyAccepted && kind == SessionKind.Primary) {
        Guid run = result.Receipt.ExecutionId!.Value;
        if (paused && active == run)
          generation = Guid.NewGuid();
        else if (current?.Id == run)
          generation = current.Value.Generation;
        messages.Operations.RecordInput(transaction, sessionId, operation, run, generation);
      }
      return (result, result.NewlyAccepted);
    });
    return new(decision.Receipt, newlyAccepted, decision.Promoted, resumed, generation, recovery);
  }
}
