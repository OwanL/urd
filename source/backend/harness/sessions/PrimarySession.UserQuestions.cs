using Urd.Core.Execution;
using Urd.Core.Tools;

namespace Urd.Core.Sessions;

public sealed partial class PrimarySession {
  // The session lock owns publication and read/answer admission. Each waiter belongs to its invoking execution.
  private readonly Dictionary<Guid, (PendingUserQuestion Question, UserQuestionReply Reply)> userQuestions = new();

  protected override bool HasPendingUserQuestion => userQuestions.Count != 0;

  public Task<PendingUserQuestion[]> ReadUserQuestionsAsync(CancellationToken cancellation = default) =>
      ReadUnderLockAsync(() => userQuestions.Values.Where(pending => !pending.Reply.Task.IsCompleted)
          .Select(pending => pending.Question).ToArray(), cancellation);

  internal Task<bool> HasPendingUserQuestionAsync(CancellationToken cancellation) =>
      ReadUnderLockAsync(() => userQuestions.Values.Any(pending => !pending.Reply.Task.IsCompleted), cancellation);

  public Task<bool> AnswerUserQuestionAsync(Guid questionId, string answer, CancellationToken cancellation = default) {
    AskUserTool.ReadRequiredText(answer, "Answer");
    return ReadUnderLockAsync(() => {
      if (!userQuestions.TryGetValue(questionId, out var pending) || !pending.Reply.TryAnswer(answer))
        return false;

      RemoveUserQuestion(questionId);
      return true;
    }, cancellation);
  }

  internal async Task<string> AskUserAsync(string question, string? context, IReadOnlyList<string> answers,
      bool background, CancellationToken cancellation, Action? onPending = null, HarnessToolContext? caller = null) {
    var pending = new PendingUserQuestion(Guid.NewGuid(), Id, question, context, answers, SourceTitle: null, Background: background);
    var reply = new UserQuestionReply();
    using var subscribed = cancellation.Register(() => reply.Cancel(cancellation));
    await ReadUnderLockAsync(() => {
      cancellation.ThrowIfCancellationRequested();
      userQuestions.Add(pending.Id, (pending, reply));
      if (caller is not null && CurrentExecution is { WorkingTime: SessionWorkingTimer timing } execution
          && execution.ExecutionId == caller.ExecutionId)
        reply.Publish(waiting => timing.SetUserWait(caller.RequestId, caller.CallId, waiting));
      PublishChange(questionsChanged: true);
      return true;
    }, cancellation);
    try {
      onPending?.Invoke();
      return await reply.Task;
    } finally {
      await ReadUnderLockAsync(() => RemoveUserQuestion(pending.Id), CancellationToken.None);
    }
  }

  private bool RemoveUserQuestion(Guid id) {
    if (!userQuestions.Remove(id))
      return false;

    PublishChange(questionsChanged: true);
    return true;
  }
}
