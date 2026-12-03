namespace Urd.Core.TranscriptProjection;

// Held only for one viewport build; the cache does not require retaining a whole message.
internal sealed record TranscriptMessageBlock(TranscriptMarkdownBlock Block, int Bytes);

internal sealed record TranscriptMessagePage(IReadOnlyList<TranscriptMessageBlock> Blocks, bool HasBefore, bool HasAfter);

internal sealed record TranscriptProjectedEntry(TranscriptProjectionEntry Row, TranscriptMessagePage Page);
