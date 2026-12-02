namespace Urd.Core.Sessions;

// Truncated means at least one field has more text. Token counts estimate only complete fields;
// a truncated or unavailable field has no count.
public sealed record ToolCallTranscript(string Input, string? Output, bool Truncated, bool ProjectionFinal,
    long? InputTokens, long? OutputTokens);
