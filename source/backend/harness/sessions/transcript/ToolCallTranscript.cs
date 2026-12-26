using System.Text.Json.Serialization;
using Urd.Core.TranscriptProjection;

namespace Urd.Core.Sessions;

// Truncated means at least one field has more text. Token counts estimate only complete fields;
// a truncated or unavailable field has no count.
public sealed record ToolCallTranscript(string Input, string? Output, bool InputTruncated, bool OutputTruncated,
    bool ProjectionFinal, long? InputTokens, long? OutputTokens) {
  public bool Truncated => InputTruncated || OutputTruncated;

  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public AskUserMarkdown? AskUserMarkdown { get; init; }

  // Timed results include their transport headers in Output for Raw. Formatted views skip that prefix.
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public int? OutputBodyOffset { get; init; }

  // Presentation only; Output always keeps the model-facing text, including any transport header.
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public IReadOnlyList<TranscriptMarkdownBlock>? OutputMarkdown { get; init; }
}
