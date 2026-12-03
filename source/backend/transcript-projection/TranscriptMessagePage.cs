namespace Urd.Core.TranscriptProjection;

// Held only for one viewport build; the cache does not require retaining a whole message.
internal sealed record TranscriptMessageBlock(TranscriptMarkdownBlock Block, int Bytes);

internal sealed record TranscriptMessagePage(IReadOnlyList<TranscriptMessageBlock> Blocks, bool HasBefore, bool HasAfter);

internal sealed record TranscriptMessageRead(TranscriptMessagePage? Page, TranscriptWindowResult? Pending = null,
    TranscriptProjectionKey? Source = null);

internal sealed record TranscriptWindowEntry(TranscriptProjectionEntry Row, TranscriptMessagePage Page);

// Extents and window coordinates distinguish shareable in-flight requests for the same row.
internal readonly record struct TranscriptFormatRequest(long EntryOrder, long EndSegment, bool Closed,
    bool Final, int? Offset, int Limit, int Before = 0);
