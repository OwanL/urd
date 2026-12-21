using Urd.Core.TranscriptProjection;

namespace Urd.Core.Sessions;

// Live only. The resulting tool output is recorded by execution, not by the browser command.
public sealed record PendingUserQuestion(Guid Id, Guid AskingSessionId, string Question, string? Context,
    IReadOnlyList<string> Answers, string? SourceTitle, bool Background) {
  public IReadOnlyList<TranscriptMarkdownBlock>? QuestionMarkdown { get; init; }
  public IReadOnlyList<TranscriptMarkdownBlock>? ContextMarkdown { get; init; }
  public IReadOnlyList<PendingUserQuestionImage> ContextImages { get; init; } = [];
  public IReadOnlyList<IReadOnlyList<TranscriptMarkdownBlock>?> AnswersMarkdown { get; init; } = [];
}

public sealed record PendingUserQuestionImage(string Key, int ByteLength, int Width, int Height);
