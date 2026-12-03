namespace Urd.Core.TranscriptProjection.Cache;

// Identity must describe the committed source, not just a formatter generation.
internal sealed record TranscriptCacheSource(Guid SessionId, Guid EntryId, string Identity);

internal sealed record TranscriptCacheRecord(
    string BlockId, int Order, int SourceStart, int SourceEnd, string ContentStamp, byte[] Body, bool Anchorable = true, int? LayoutOrder = null, IReadOnlyList<TranscriptSupportKey>? SupportKeys = null);

internal sealed record TranscriptCacheToken(TranscriptCacheSource Source, long Generation);
