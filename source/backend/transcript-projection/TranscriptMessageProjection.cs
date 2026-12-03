using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Urd.Core.MarkdownRendering;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.TranscriptProjection.Cache;

namespace Urd.Core.TranscriptProjection;

// Projects immutable text extents; cache bodies are hints, never authority for an entry.
internal sealed class TranscriptMessageProjection : IDisposable {
  private readonly MessageContentReader content;
  private readonly TranscriptCache? cache;
  private readonly Lock[] builders = Enumerable.Range(0, 16).Select(_ => new Lock()).ToArray();
  private readonly Lock liveGate = new();
  private TranscriptOpenMessage? open;

  internal TranscriptMessageProjection(MessageContentReader content, string cachePath) {
    this.content = content;
    cache = TryCache(() => TranscriptCache.OpenRecovering(cachePath, TranscriptMarkdownFormatter.RepresentationVersion));
  }

  internal TranscriptMessagePage Read(Guid sessionId, TranscriptProjectionEntry row,
      TranscriptSourceAnchor? anchor, int limit, CancellationToken cancellation) {
    lock (builders[(int)(row.Ordinal & 15)]) {
      cancellation.ThrowIfCancellationRequested();
      return ReadMessage(sessionId, row, anchor, limit, cancellation);
    }
  }

  private TranscriptMessagePage ReadMessage(Guid sessionId, TranscriptProjectionEntry row,
      TranscriptSourceAnchor? anchor, int limit, CancellationToken cancellation) {
    TranscriptTextFacts facts = row.Entry.Text!;
    MessageRef message = facts.From.Message;
    var identity = new TranscriptMarkdownIdentity(row.Entry.Entry.EntryId, message.MessageId, row.Ordinal);
    // A row ordinal is never recycled when a response is retracted. Its settled blocks
    // can accumulate under this identity, but only become readable after it closes.
    string stamp = string.Create(CultureInfo.InvariantCulture,
        $"{MarkdownRenderIndex.PipelineVersion}:{message.ExecutionId:N}:{message.HistoryRevision}:{row.Ordinal}:{facts.From.SegmentIndex}");
    var source = new TranscriptCacheSource(sessionId, identity.EntryId, stamp);
    if (message.Role == MessageRole.Assistant && anchor is null
        && ReadLiveTail(sessionId, facts, identity, source, limit, cancellation) is { } live)
      return live;
    if (facts.IsClosed && cache is not null && TryCache(() => cache.Open(source)) is { } token)
      return ReadSettled(sessionId, facts, identity, token, anchor, limit, cancellation);
    return Build(sessionId, facts, identity, anchor, limit, null, cancellation);
  }

  private TranscriptMessagePage? ReadLiveTail(Guid sessionId, TranscriptTextFacts facts, TranscriptMarkdownIdentity identity,
      TranscriptCacheSource source, int limit, CancellationToken cancellation) {
    lock (liveGate) {
      if (facts.IsClosed && open?.SessionId != sessionId)
        return null;
      MessageContentExtent extent = content.CaptureSourceExtent(sessionId, facts.From.Message, facts);
      if (open is null || !open.Matches(sessionId, extent)) {
        if (facts.IsClosed)
          return null;
        TranscriptCacheToken? token = cache is null ? null : TryCache(() => cache.Open(source));
        open = new(sessionId, extent, identity, Begin(token));
      }
      if (open.NextSegment > extent.AvailableThrough.SegmentIndex)
        return null;

      try {
        TranscriptMessagePage page = open.Advance(content, extent, limit, cancellation);
        content.ValidateSourceExtent(extent);
        if (facts.IsClosed) {
          open.CompleteCache();
          open = null;
        }
        return page;
      } catch {
        open = null;
        throw;
      }
    }
  }

  private TranscriptMessagePage ReadSettled(Guid sessionId, TranscriptTextFacts facts, TranscriptMarkdownIdentity identity,
      TranscriptCacheToken token, TranscriptSourceAnchor? anchor, int limit, CancellationToken cancellation) {
    int? offset = Offset(anchor);
    int? total = TryCache(() => cache!.TotalBlocks(token));
    if (total == 0)
      return new([], false, false);
    if (total > 0) {
      var records = TryCache(() => cache!.Read(token, offset, limit + 1));
      if (records is { Count: > 0 } && Covers(records, total.Value, limit + 1, fromTail: offset is null)
          && TryCache(() => Decode(records, identity)) is { } blocks)
        return Page(blocks, anchor, limit);
    }
    return Build(sessionId, facts, identity, anchor, limit, token, cancellation);
  }

  private TranscriptMessagePage Build(Guid sessionId, TranscriptTextFacts facts, TranscriptMarkdownIdentity identity,
      TranscriptSourceAnchor? anchor, int limit, TranscriptCacheToken? token, CancellationToken cancellation) {
    MessageContentExtent extent = content.CaptureSourceExtent(sessionId, facts.From.Message, facts);
    string source = TranscriptSourceAppend.ReadWhole(content, extent, cancellation);
    var window = new MessageWindowBuilder(Offset(anchor), limit);
    TranscriptCachePublication? publication = Begin(token);
    foreach (TranscriptMarkdownBlock block in TranscriptMarkdownFormatter.Format(source, identity,
        localImages: facts.From.Message.Role == MessageRole.Assistant)) {
      cancellation.ThrowIfCancellationRequested();
      byte[] body = TranscriptMarkdownFormatter.Encode(block);
      window.Add(new(block, body.Length));
      publication?.Add(block, body);
    }
    content.ValidateSourceExtent(extent);
    publication?.Complete();
    return window.Finish();
  }

  private static TranscriptMessagePage Page(TranscriptMessageBlock[] blocks, TranscriptSourceAnchor? anchor, int limit) {
    var window = new MessageWindowBuilder(Offset(anchor), limit);
    foreach (TranscriptMessageBlock block in blocks)
      window.Add(block);
    return window.Finish();
  }

  private static bool Covers(IReadOnlyList<TranscriptCacheRecord> records, int total, int limit, bool fromTail) {
    int first = records[0].Order, last = records[^1].Order;
    return first >= 0 && last < total && last - first + 1 == records.Count
        && (fromTail ? last == total - 1 && records.Count == Math.Min(total, limit)
            : records.Count == Math.Min(total - first, limit));
  }

  private static TranscriptMessageBlock[] Decode(IReadOnlyList<TranscriptCacheRecord> records,
      TranscriptMarkdownIdentity identity) => records.Select(record => {
        TranscriptMarkdownBlock block = TranscriptMarkdownFormatter.Decode(record.Body);
        if (block.Id != record.BlockId || block.Identity != identity || block.ContentStamp != record.ContentStamp
            || block.Order != record.Order || block.Source.Start != record.SourceStart || block.Source.End != record.SourceEnd
            || record.Anchorable != (block.Kind == TranscriptMarkdownBlockKind.Markdown))
          throw new InvalidDataException("A cached transcript block does not match its manifest.");
        return new TranscriptMessageBlock(block, record.Body.Length);
      }).ToArray();

  private static int? Offset(TranscriptSourceAnchor? anchor) {
    if (anchor is null)
      return null;
    return anchor.Before && anchor.Utf8Offset > 0 ? anchor.Utf8Offset - 1 : anchor.Utf8Offset;
  }

  internal void RetractSession(Guid sessionId) {
    lock (liveGate) {
      if (open?.SessionId == sessionId)
        open = null;
    }
    TryCache(() => {
      cache?.RetractSession(sessionId);
      return true;
    });
  }

  internal void RetractAll() {
    lock (liveGate)
      open = null;
    TryCache(() => {
      cache?.RetractAll();
      return true;
    });
  }

  private TranscriptCachePublication? Begin(TranscriptCacheToken? token) =>
      token is not null && TryCache(() => cache!.BeginMessage(token)) is { } generation ? new(cache!, generation) : null;

  internal static T? TryCache<T>(Func<T> operation) {
    try {
      return operation();
    } catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException or JsonException
        or InvalidDataException) {
      // A cache miss is not a history failure.
      return default;
    }
  }

  public void Dispose() => cache?.Dispose();
}
