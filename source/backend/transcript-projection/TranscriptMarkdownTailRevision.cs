namespace Urd.Core.TranscriptProjection;

// Apply the optional layout change to the prior prefix, append Settled and
// replace Frontier together. Blocks in the prefix never need to be reparsed
// for layout alone. A non-null provisional order starts a mutable layout range.
internal sealed record TranscriptMarkdownTailRevision(
    long Revision, int SourceUtf8Bytes, bool IsComplete,
    IReadOnlyList<TranscriptMarkdownBlock> Settled, IReadOnlyList<TranscriptMarkdownBlock> Frontier,
    TranscriptMarkdownTailWork Work, TranscriptMarkdownListLayout? ListLayout = null, int? ProvisionalFirstOrder = null);

internal readonly record struct TranscriptMarkdownTailWork(
    int AppendedUtf8Bytes, long FormattedUtf8Bytes, int RetainedUtf8Bytes);
