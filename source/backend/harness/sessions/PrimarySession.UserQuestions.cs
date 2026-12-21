using Microsoft.Extensions.AI;
using Urd.Core.MarkdownRendering;
using Urd.Core.Tools;

namespace Urd.Core.Sessions;

public sealed partial class PrimarySession {
  private static readonly QuestionImageBudget questionImageBudget = new(64 * 1024 * 1024);

  // The session lock owns publication and read/answer admission. Each waiter belongs to its invoking execution.
  private readonly Dictionary<Guid, (PendingUserQuestion Question, TaskCompletionSource<string> Reply,
      PendingQuestionImages? Images)> userQuestions = new();

  protected override bool HasPendingUserQuestion => userQuestions.Count != 0;

  public Task<PendingUserQuestion[]> ReadUserQuestionsAsync(CancellationToken cancellation = default) =>
      ReadUnderLockAsync(() => userQuestions.Values.Where(pending => !pending.Reply.Task.IsCompleted)
          .Select(pending => pending.Question).ToArray(), cancellation);

  internal Task<bool> HasPendingUserQuestionAsync(CancellationToken cancellation) =>
      ReadUnderLockAsync(() => userQuestions.Values.Any(pending => !pending.Reply.Task.IsCompleted), cancellation);

  public Task<DataContent?> ReadUserQuestionImageAsync(Guid questionId, string key,
      CancellationToken cancellation = default) {
    if (questionId == Guid.Empty || !MarkdownImageTarget.IsKey(key))
      return Task.FromResult<DataContent?>(null);
    return ReadUnderLockAsync(() => userQuestions.TryGetValue(questionId, out var pending)
        && !pending.Reply.Task.IsCompleted && pending.Images is { } images
        && (images.ExecutionId is not { } executionId || CanRecordExecution(executionId))
            ? images.Read(key) : null, cancellation);
  }

  public Task<bool> AnswerUserQuestionAsync(Guid questionId, string answer, CancellationToken cancellation = default) {
    AskUserTool.ReadRequiredText(answer, "Answer");
    return ReadUnderLockAsync(() => {
      if (!userQuestions.TryGetValue(questionId, out var pending) || !pending.Reply.TrySetResult(answer))
        return false;

      RemoveUserQuestion(questionId);
      return true;
    }, cancellation);
  }

  internal async Task<string> AskUserAsync(string question, string? context, IReadOnlyList<string> answers,
      bool background, CancellationToken cancellation, Action? onPending = null, HarnessToolContext? caller = null) {
    var id = Guid.NewGuid();
    var markdown = AskUserMarkdown.Create(question, context, answers, id, cancellation, localContextImages: true);
    using var images = markdown.Context?.Any(block => block.Values.Any(value => value.Kind == MarkdownValueKind.ImageKey)) == true
        ? new PendingQuestionImages(questionImageBudget, caller?.ExecutionId) : null;
    IReadOnlyList<PendingUserQuestionImage> descriptors = [];
    if (images is not null && context is not null) {
      // Admit file access under the stop fence, but never hold the session lock across I/O.
      string? directory = await ReadUnderLockAsync(() => {
        CheckCaller();
        return WorkingDirectory;
      }, cancellation);
      descriptors = images.Capture(context, directory, cancellation);
    }
    var pending = new PendingUserQuestion(id, Id, question, context, answers, SourceTitle: null, Background: background) {
      QuestionMarkdown = markdown.Question,
      ContextMarkdown = markdown.Context,
      ContextImages = descriptors,
      AnswersMarkdown = markdown.Choices
    };
    var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    using var subscribed = cancellation.Register(() => reply.TrySetCanceled(cancellation));
    await ReadUnderLockAsync(() => {
      CheckCaller();
      userQuestions.Add(pending.Id, (pending, reply, images));
      caller?.SetWaitingForUser?.Invoke(true);
      PublishChange(questionsChanged: true);
      return true;
    }, cancellation);
    try {
      onPending?.Invoke();
      return await reply.Task;
    } finally {
      await ReadUnderLockAsync(() => RemoveUserQuestion(pending.Id), CancellationToken.None);
    }

    // Stop fences the execution under this lock before the call's cancellation token is signalled.
    void CheckCaller() {
      cancellation.ThrowIfCancellationRequested();
      if (caller is not null && !CanRecordExecution(caller.ExecutionId))
        throw new OperationCanceledException(cancellation);
    }
  }

  private bool RemoveUserQuestion(Guid id) {
    if (!userQuestions.Remove(id))
      return false;

    PublishChange(questionsChanged: true);
    return true;
  }
}
