using Urd.Core.Sessions;

namespace Urd.Core.TranscriptProjection;

// The ordinal is never recycled and the message's request cannot change in
// place. The remaining fields distinguish committed prefixes and closure.
internal sealed record TranscriptExactKey(Guid SessionId, TranscriptMarkdownIdentity Identity, TranscriptTextFacts Facts, TranscriptSimplifiedSeek? SimplifiedSeek = null, bool AllowAppend = false) {
  internal long EntryOrder => Identity.EntryOrder;
}
