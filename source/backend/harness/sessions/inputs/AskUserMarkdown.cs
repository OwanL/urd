using System.Text.Json;
using Urd.Core.TranscriptProjection;
using Urd.Core.Tools;

namespace Urd.Core.Sessions;

// Optional, bounded presentation. The original question and choices remain authoritative.
public sealed record AskUserMarkdown(IReadOnlyList<TranscriptMarkdownBlock>? Question,
    IReadOnlyList<TranscriptMarkdownBlock>? Context, IReadOnlyList<IReadOnlyList<TranscriptMarkdownBlock>?> Choices) {
  internal static AskUserMarkdown Create(string question, string? context, IReadOnlyList<string> choices,
      Guid sourceId, CancellationToken cancellation, bool localContextImages = false) => new(
      TranscriptMarkdownPreview.Format(question, sourceId, cancellation: cancellation),
      context is null ? null : TranscriptMarkdownPreview.Format(context, sourceId,
          localImages: localContextImages, cancellation: cancellation),
      choices.Select(choice => TranscriptMarkdownPreview.Format(choice, sourceId, cancellation: cancellation)).ToArray());

  internal static AskUserMarkdown? FromInput(string input, Guid sourceId, CancellationToken cancellation) {
    try {
      using var document = JsonDocument.Parse(input);
      var root = document.RootElement;
      if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("question", out var question)
          || question.ValueKind != JsonValueKind.String || !root.TryGetProperty("choices", out var choices)
          || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() > 6)
        return null;
      string? questionText = question.GetString();
      if (string.IsNullOrWhiteSpace(questionText) || questionText.Length > AskUserTool.MaxTextLength)
        return null;
      string? context = null;
      if (root.TryGetProperty("context", out var contextValue)) {
        if (contextValue.ValueKind != JsonValueKind.String && contextValue.ValueKind != JsonValueKind.Null)
          return null;
        context = contextValue.GetString();
        if (context?.Length > AskUserTool.MaxTextLength)
          return null;
      }
      var values = new List<string>();
      foreach (var choice in choices.EnumerateArray()) {
        if (choice.ValueKind != JsonValueKind.String)
          return null;
        string? value = choice.GetString();
        if (string.IsNullOrWhiteSpace(value) || value.Length > AskUserTool.MaxTextLength || values.Contains(value, StringComparer.Ordinal))
          return null;
        values.Add(value);
      }
      return Create(questionText, context, values, sourceId, cancellation);
    } catch (JsonException) {
      return null;
    }
  }
}
