namespace Urd.Core.TranscriptProjection;

// Held only for one viewport build; the cache does not require retaining a whole message.
internal sealed record TranscriptMessageBlock(TranscriptMarkdownBlock Block, int Bytes, int? LayoutOrder = null) {
  internal static TranscriptMessageBlock Encode(TranscriptMarkdownBlock raw) {
    var block = raw.ContentStamp.Length == 0 ? TranscriptMarkdownFormatter.Stamp(raw) : raw;
    return new(block, TranscriptMarkdownFormatter.Encode(block).Length);
  }

  internal TranscriptMessageBlock Rerank(int order) {
    if (Block.Order == order) return this;
    var block = Block with { Order = order };
    return this with { Block = block, Bytes = Bytes == 0 ? 0 : TranscriptMarkdownFormatter.Encode(block).Length };
  }

  internal TranscriptMessageBlock Apply(TranscriptMarkdownListLayout layout) {
    var revised = layout.Apply(Block);
    if (ReferenceEquals(revised, Block)) return this;
    if (Bytes == 0) return this with { Block = revised };
    revised = TranscriptMarkdownFormatter.Stamp(revised);
    return this with { Block = revised, Bytes = TranscriptMarkdownFormatter.Encode(revised).Length };
  }
}

internal sealed record TranscriptMessagePage(IReadOnlyList<TranscriptMessageBlock> Blocks, bool HasBefore, bool HasAfter,
    TranscriptSupportDisk? SupportDisk = null);

internal sealed record TranscriptMessageRead(TranscriptMessagePage? Page, TranscriptWindowResult? Pending = null,
    TranscriptExactKey? ExactKey = null);

internal sealed record TranscriptProjectedEntry(TranscriptProjectionEntry Row, TranscriptMessagePage Page);

// Extents and window coordinates distinguish shareable in-flight requests for the same row.
internal readonly record struct TranscriptFormatRequest(long EntryOrder, long EndSegment, bool Closed,
    bool Final, int? Offset, int Limit, bool CompleteCache = false, long SupportReplay = 0);
