using System.Text.Json.Serialization;
using Urd.Core.TranscriptProjection;

namespace Urd.Core.Sessions;

// Truncated means at least one field has more text. Token counts estimate only complete fields;
// a truncated or unavailable field has no count.
public sealed record ToolCallTranscript(string Input, string? Output, bool InputTruncated, bool OutputTruncated,
    bool ProjectionFinal, long? InputTokens, long? OutputTokens) {
  public bool Truncated => InputTruncated || OutputTruncated;

  // Presentation only; Output always keeps the model-facing text, including any transport header.
  [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  internal IReadOnlyList<TranscriptMarkdownBlock>? OutputMarkdown { get; init; }
}
