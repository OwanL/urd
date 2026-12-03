using Urd.Core.Sessions;

namespace Urd.Core.TranscriptProjection;

// The ordinal identifies an immutable row. Source facts distinguish committed prefixes and closure.
internal sealed record TranscriptProjectionKey(Guid SessionId, TranscriptMarkdownIdentity Identity,
    TranscriptTextFacts Facts, TranscriptMessageSeek Seek, bool AllowAppend = false) {
  internal long EntryOrder => Identity.EntryOrder;
}

internal readonly record struct TranscriptMessageSeek(int? Offset, int Limit, int Before = 0);
