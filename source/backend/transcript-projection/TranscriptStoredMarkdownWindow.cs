namespace Urd.Core.TranscriptProjection;

internal sealed record TranscriptStoredMarkdownWindow(
    IReadOnlyList<TranscriptMarkdownBlock> Blocks, bool HasBefore, bool HasAfter);
