namespace Urd.Core.TranscriptProjection;

// Apply Settled after the previous settled prefix and replace the entire prior
// Frontier, together. A block must never appear in both collections.
internal sealed record TranscriptMarkdownTailRevision(
    long Revision, int SourceUtf8Bytes, bool IsComplete,
    IReadOnlyList<TranscriptMarkdownBlock> Settled, IReadOnlyList<TranscriptMarkdownBlock> Frontier,
    TranscriptMarkdownTailWork Work);

internal readonly record struct TranscriptMarkdownTailWork(
    int AppendedUtf8Bytes, long FormattedUtf8Bytes, int RetainedUtf8Bytes);
