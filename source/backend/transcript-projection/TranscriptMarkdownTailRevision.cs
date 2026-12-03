namespace Urd.Core.TranscriptProjection;

// Apply the optional suffix replacement and layout change, append Settled and
// replace Frontier together. A provisional order starts a mutable range.
internal sealed record TranscriptMarkdownTailRevision(
    long Revision, int SourceUtf8Bytes, bool IsComplete,
    IReadOnlyList<TranscriptMarkdownBlock> Settled, IReadOnlyList<TranscriptMarkdownBlock> Frontier,
    TranscriptMarkdownTailWork Work, TranscriptMarkdownListLayout? ListLayout = null, int? ProvisionalFirstOrder = null,
    int? ReplacingSettledFrom = null, int? ProvisionalParagraphFirstOrder = null,
    IReadOnlyList<TranscriptMarkdownReferenceRepair>? ReferenceRepairs = null);

internal readonly record struct TranscriptMarkdownTailWork(
    int AppendedUtf8Bytes, long FormattedUtf8Bytes, int RetainedUtf8Bytes);
