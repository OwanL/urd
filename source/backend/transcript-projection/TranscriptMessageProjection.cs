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
  private const int RecentWindowBudget = 512 * 1024;
  private readonly MessageContentReader content;
  private readonly TranscriptCache? cache;
  private readonly TranscriptFormatScheduler formats;
  private readonly TranscriptExactProjection exact;
  private readonly Action<Guid, bool, CancellationToken>? beforeFormatting;
  private long supportReplayId;
  private readonly Lock liveGate = new();
  private readonly Dictionary<long, TranscriptOpenMessage> open = new();
  private readonly LinkedList<(TranscriptFormatRequest Request, Guid SessionId, TranscriptMessagePage Page, int Bytes)> recent = new();
  private int recentBytes;

  internal TranscriptMessageProjection(MessageContentReader content, string cachePath,
      TranscriptFormatScheduler formats, TranscriptExactProjection exact, Action<Guid, bool, CancellationToken>? beforeFormatting) {
    this.content = content;
    this.formats = formats;
    this.exact = exact;
    this.beforeFormatting = beforeFormatting;
    cache = TryCache(() => TranscriptCache.OpenRecovering(cachePath, TranscriptMarkdownFormatter.RepresentationVersion,
        256L * 1024 * 1024));
  }

  internal async Task<TranscriptMessageRead> ReadAsync(Guid sessionId, TranscriptProjectionEntry row,
      TranscriptSourceAnchor? anchor, int limit, CancellationToken cancellation, bool background = false, bool retryExact = false) {
    cancellation.ThrowIfCancellationRequested();
    TranscriptTextFacts facts = row.Entry.Text!;
    MessageRef message = facts.From.Message;
    var identity = new TranscriptMarkdownIdentity(row.Entry.Entry.EntryId, message.MessageId, row.Ordinal);
    // A row ordinal is never recycled when a response is retracted. Its settled blocks
    // can accumulate under this identity, but only become readable after it closes.
    string stamp = string.Create(CultureInfo.InvariantCulture,
        $"{MarkdownRenderIndex.PipelineVersion}:{message.ExecutionId:N}:{message.HistoryRevision}:{row.Ordinal}:{facts.From.SegmentIndex}");
    var source = new TranscriptCacheSource(sessionId, identity.EntryId, stamp);
    var request = new TranscriptFormatRequest(row.Ordinal, facts.AvailableThrough.SegmentIndex, facts.IsClosed,
        facts.FinalOutputCommitted, Offset(anchor), limit);
    if (facts.IsClosed && (FindRecent(request) ?? ReadSettled(cache, source, identity, anchor, limit)) is { } warm)
      return new(warm);
    var key = new TranscriptExactKey(sessionId, identity, facts);
    if (ReadExact(knownOnly: true) is { } exactRead)
      return exactRead;
    try {
      return new(await formats.RunAsync(request, token => Format(sessionId, facts, identity, source, request, anchor, token),
          background, cancellation));
    } catch (Exception error) when (error is TranscriptSettlementRebuildException or MarkdownAncestryLimitException) {
      cancellation.ThrowIfCancellationRequested();
      return ReadExact(knownOnly: false)!;
    }

    TranscriptMessageRead? ReadExact(bool knownOnly) {
      long observed = exact.Queue.Version;
      if (exact.Read(key, anchor, limit, out bool busy) is { } cached)
        return new(cached, ExactKey: key);
      if (knownOnly && !exact.Queue.Knows(key))
        return null;
      var result = exact.Queue.Request(key, background, retryExact, observed, cacheBusy: busy);
      if (busy && !background && result is TranscriptWindowResult.Deferred)
        exact.WakeWhenReadable();
      return new(null, result);
    }
  }

  private TranscriptMessagePage Format(Guid sessionId, TranscriptTextFacts facts, TranscriptMarkdownIdentity identity,
      TranscriptCacheSource source, TranscriptFormatRequest request, TranscriptSourceAnchor? anchor,
      CancellationToken cancellation) {
    cancellation.ThrowIfCancellationRequested();
    // Another request for this message may have published while this one was queued.
    if (facts.IsClosed && (FindRecent(request) ?? ReadSettled(cache, source, identity, anchor, request.Limit)) is { } warm)
      return warm;
    beforeFormatting?.Invoke(identity.EntryId, false, cancellation);
    if (facts.From.Message.Role == MessageRole.Assistant && anchor is null
        && ReadLiveTail(sessionId, facts, identity, source, request.Limit, cancellation) is { } live)
      return live;
    if (facts.IsClosed)
      return FormatWindow(sessionId, facts, identity, source, request, cancellation);
    return Build(sessionId, facts, identity, anchor, request.Limit, null, cancellation);
  }

  private TranscriptMessagePage FormatWindow(Guid sessionId, TranscriptTextFacts facts, TranscriptMarkdownIdentity identity,
      TranscriptCacheSource source, TranscriptFormatRequest request, CancellationToken cancellation) {
    MessageContentExtent extent = content.CaptureSourceExtent(sessionId, facts.From.Message, facts);
    bool localImages = facts.From.Message.Role == MessageRole.Assistant;
    var window = new MessageWindowBuilder(request.Offset, request.Limit, layoutOnly: true);
    if (!TranscriptMarkdownFormatter.TrySettle(TranscriptSourceAppend.Read(content, extent, cancellation), identity,
        localImages, block => window.Add(new(block, 0)), window.Apply, cancellation, window.CanStopAt,
        update => window.BeginRevision(update), deferUnprovedSettlement: true, capture: TranscriptSupportCapture.Retain)
        || window.HasReferenceGap)
      throw new TranscriptSettlementRebuildException();
    content.ValidateSourceExtent(extent);
    cancellation.ThrowIfCancellationRequested();
    var page = window.Finish();
    page = page with { Blocks = page.Blocks.Select(item => TranscriptMessageBlock.Encode(item.Block)
        with { LayoutOrder = item.LayoutOrder }).ToArray() };
    Remember(request, sessionId, page);
    if (cache is not null) {
      var complete = request with { Offset = null, Limit = 1, CompleteCache = true };
      formats.TryWarm(complete, token => WarmCacheOrRequestExact(sessionId, facts, identity, source, request, token));
    }
    return page;
  }

  private TranscriptMessagePage WarmCacheOrRequestExact(Guid sessionId, TranscriptTextFacts facts, TranscriptMarkdownIdentity identity,
      TranscriptCacheSource source, TranscriptFormatRequest request, CancellationToken cancellation) {
    var key = new TranscriptExactKey(sessionId, identity, facts);
    long observed = exact.Queue.Version;
    if (exact.Queue.Knows(key) || exact.Read(key, null, 1, out _) is not null)
      return new([], false, false);
    try {
      return WarmCache(sessionId, facts, identity, source, request, cancellation);
    } catch (Exception error) when (error is TranscriptSettlementRebuildException or MarkdownAncestryLimitException) {
      exact.Queue.Request(key, warm: true, retry: false, observed);
      return new([], false, false);
    }
  }

  private TranscriptMessagePage WarmCache(Guid sessionId, TranscriptTextFacts facts, TranscriptMarkdownIdentity identity,
      TranscriptCacheSource source, TranscriptFormatRequest request, CancellationToken cancellation) {
    cancellation.ThrowIfCancellationRequested();
    if (ReadSettled(cache, source, identity, null, 1) is { } warm)
      return warm;
    beforeFormatting?.Invoke(identity.EntryId, true, cancellation);
    var token = cache is null ? null : TryCache(() => cache.Open(source));
    if (token is null)
      return new([], false, false);
    if (FindRecent(request) is not { HasBefore: false, HasAfter: false } complete
        || complete.Blocks.Any(item => item.Block.Values.Any(value => value.Key is not null)))
      return Build(sessionId, facts, identity, null, 1, token, cancellation);

    MessageContentExtent extent = content.CaptureSourceExtent(sessionId, facts.From.Message, facts);
    var publication = Begin(token);
    if (publication is not null) {
      foreach (var block in complete.Blocks.Select(item => item.Block)) {
        cancellation.ThrowIfCancellationRequested();
        publication.Add(block, TranscriptMarkdownFormatter.Encode(block));
      }
      content.ValidateSourceExtent(extent);
      publication.Complete();
    }
    return complete;
  }

  private TranscriptMessagePage? ReadLiveTail(Guid sessionId, TranscriptTextFacts facts, TranscriptMarkdownIdentity identity,
      TranscriptCacheSource source, int limit, CancellationToken cancellation) {
    long order = identity.EntryOrder;
    TranscriptOpenMessage? live;
    lock (liveGate)
      live = open.GetValueOrDefault(order);
    if (facts.IsClosed && live is null)
      return null;
    MessageContentExtent extent = content.CaptureSourceExtent(sessionId, facts.From.Message, facts);
    if (live is null || !live.Matches(sessionId, extent)) {
      if (facts.IsClosed)
        return null;
      TranscriptCacheToken? token = cache is null ? null : TryCache(() => cache.Open(source));
      live = new(sessionId, extent, identity, Begin(token));
      lock (liveGate) {
        if (open.Count >= TranscriptFormatScheduler.Capacity)
          open.Remove(open.Keys.First());
        open[order] = live;
      }
    }
    if (live.NextSegment > extent.AvailableThrough.SegmentIndex)
      return null;

    try {
      TranscriptMessagePage page = live.Advance(content, extent, limit, cancellation);
      content.ValidateSourceExtent(extent);
      if (facts.IsClosed) {
        live.CompleteCache();
        RemoveOpen(order);
      }
      return page;
    } catch (Exception error) when (error is TranscriptSettlementRebuildException or MarkdownAncestryLimitException) {
      throw; // Keep the live marker, not the oversized suffix.
    } catch {
      RemoveOpen(order);
      throw;
    }
  }

  internal static TranscriptMessagePage? ReadSettled(TranscriptCache? cache, TranscriptCacheSource source, TranscriptMarkdownIdentity identity,
      TranscriptSourceAnchor? anchor, int limit) => ReadCachedPage(cache, source, identity, Offset(anchor), limit);

  internal static TranscriptMessagePage? ReadCachedPage(TranscriptCache? cache, TranscriptCacheSource source,
      TranscriptMarkdownIdentity identity, int? offset, int limit, bool selfContained = false) {
    if (cache is null || TryCache(() => cache.Find(source)) is not { } token)
      return null;
    int? total = TryCache(() => cache.TotalLayoutBlocks(token));
    if (total == 0)
      return new([], false, false);
    if (total > 0) {
      var records = TryCache(() => cache.ReadLayout(token, offset, limit + 1));
      if (records is { Count: > 0 } && Covers(records, total.Value, limit + 1, fromTail: offset is null)
          && (selfContained ? [] : TryCache(() => cache.ReadLayouts(token, records[0].Order, records[^1].Order + 1))) is { } layouts
          && TryCache(() => Decode(records, layouts, identity)) is { } blocks) {
        bool tail = offset is null;
        var selected = (tail ? blocks.TakeLast(limit) : blocks.Take(limit)).ToArray();
        return new(selected, selected[0].LayoutOrder > 0, selected[^1].LayoutOrder < total.Value - 1,
            selfContained ? null : new(cache, token));
      }
    }
    return null;
  }

  private TranscriptMessagePage Build(Guid sessionId, TranscriptTextFacts facts, TranscriptMarkdownIdentity identity,
      TranscriptSourceAnchor? anchor, int limit, TranscriptCacheToken? token, CancellationToken cancellation) {
    MessageContentExtent extent = content.CaptureSourceExtent(sessionId, facts.From.Message, facts);
    bool localImages = facts.From.Message.Role == MessageRole.Assistant;
    var window = new MessageWindowBuilder(Offset(anchor), limit, layoutOnly: true);
    var publication = Begin(token);
    if (!TranscriptMarkdownFormatter.TrySettle(TranscriptSourceAppend.Read(content, extent, cancellation),
        identity, localImages, block => Add(TranscriptMarkdownFormatter.Stamp(block)), ApplyLayout, cancellation,
        beginRevision: BeginRevision, deferUnprovedSettlement: true, capture: TranscriptSupportCapture.Retain))
      throw new TranscriptSettlementRebuildException();
    content.ValidateSourceExtent(extent);
    bool complete = publication?.Complete() == true;
    if (window.HasReferenceGap)
      return (complete && token is not null ? ReadSettled(cache, token.Source, identity, anchor, limit) : null)
          ?? throw new TranscriptSettlementRebuildException();
    return window.Finish();

    void BeginRevision(TranscriptMarkdownTailRevision revision) {
      window.BeginRevision(revision, TranscriptMessageBlock.Encode);
      if (revision.ReferenceRepairs is { } repairs)
        publication?.ApplyReferenceRepairs(repairs);
      if (revision.ReplacingSettledFrom is int firstOrder) publication?.ReplaceSuffix(firstOrder);
    }

    void ApplyLayout(TranscriptMarkdownListLayout layout) {
      window.Apply(layout);
      publication?.Apply(layout);
    }

    void Add(TranscriptMarkdownBlock block) {
      cancellation.ThrowIfCancellationRequested();
      byte[]? body = block.Kind == TranscriptMarkdownBlockKind.Markdown || publication is not null
          ? TranscriptMarkdownFormatter.Encode(block) : null;
      window.Add(new(block, body?.Length ?? 0));
      if (body is not null) publication?.Add(block, body);
    }
  }

  private static bool Covers(IReadOnlyList<TranscriptCacheRecord> records, int total, int limit, bool fromTail) {
    if (records[0].LayoutOrder is not int first || records[^1].LayoutOrder is not int last
        || first < 0 || last >= total || last - first + 1 != records.Count)
      return false;
    for (int i = 0; i < records.Count; i++)
      if (records[i].LayoutOrder != first + i || (i > 0 && records[i - 1].Order >= records[i].Order)) return false;
    return fromTail ? last == total - 1 && records.Count == Math.Min(total, limit)
        : records.Count == Math.Min(total - first, limit);
  }

  private static TranscriptMessageBlock[] Decode(IReadOnlyList<TranscriptCacheRecord> records,
      IReadOnlyList<TranscriptMarkdownListLayout> layouts, TranscriptMarkdownIdentity identity) => records.Select(record => {
        TranscriptMarkdownBlock block = DecodeRecord(record, identity);
        var projected = new TranscriptMessageBlock(block, record.Body.Length, record.LayoutOrder).Rerank(record.Order);
        foreach (var layout in layouts)
          projected = projected.Apply(layout);
        return projected;
      }).ToArray();

  internal static TranscriptMarkdownBlock DecodeRecord(TranscriptCacheRecord record, TranscriptMarkdownIdentity identity) {
    TranscriptMarkdownBlock block = TranscriptMarkdownFormatter.Decode(record.Body);
    if (block.Id != record.BlockId || block.Identity != identity || block.ContentStamp != record.ContentStamp
        || block.Source.Start != record.SourceStart || block.Source.End != record.SourceEnd
        || record.Anchorable != (block.Kind == TranscriptMarkdownBlockKind.Markdown))
      throw new InvalidDataException("A cached transcript block does not match its manifest.");
    return block;
  }

  internal async Task ReplaySupportAsync(TranscriptExactKey source, HashSet<TranscriptSupportKey> wanted,
      TranscriptSupportClosure closure, CancellationToken cancellation) {
    // Each replay mutates only this caller's exact, post-trim requirements.
    // Admit it on the ordinary scheduler, without sharing concurrent closures.
    var request = new TranscriptFormatRequest(source.EntryOrder, source.Facts.AvailableThrough.SegmentIndex,
        source.Facts.IsClosed, source.Facts.FinalOutputCommitted, null, 1,
        SupportReplay: Interlocked.Increment(ref supportReplayId));
    await formats.RunAsync(request, token => {
      MessageContentExtent extent = content.CaptureSourceExtent(source.SessionId, source.Facts.From.Message, source.Facts);
      var capture = new TranscriptSupportCapture((key, parts) => {
        if (!wanted.Remove(key)) return;
        closure.Prove(key, parts, token);
      });
      try {
        TranscriptMarkdownFormatter.TrySettle(TranscriptSourceAppend.Read(content, extent, token), source.Identity,
            source.Facts.From.Message.Role == MessageRole.Assistant, _ => { }, _ => { }, token,
            (_, _) => wanted.Count == 0, deferUnprovedSettlement: true, capture: capture, completeExtent: extent.IsClosed);
      } catch (Exception error) when (error is TranscriptSettlementRebuildException or MarkdownAncestryLimitException) {
        if (wanted.Count != 0) throw TranscriptSupportException.Unavailable();
      }
      content.ValidateSourceExtent(extent);
      return new([], false, false);
    }, background: false, cancellation);
  }

  internal static int? Offset(TranscriptSourceAnchor? anchor) {
    if (anchor is null)
      return null;
    return anchor.Before && anchor.Utf8Offset > 0 ? anchor.Utf8Offset - 1 : anchor.Utf8Offset;
  }

  private TranscriptMessagePage? FindRecent(TranscriptFormatRequest request) {
    lock (liveGate) {
      for (var node = recent.First; node is not null; node = node.Next) {
        if (node.Value.Request != request)
          continue;
        recent.Remove(node);
        recent.AddFirst(node);
        return node.Value.Page;
      }
      return null;
    }
  }

  private void Remember(TranscriptFormatRequest request, Guid sessionId, TranscriptMessagePage page) {
    int bytes = page.Blocks.Sum(block => block.Bytes);
    // These pages can be reconstructed without retaining raw value parts in the hot LRU.
    if (page.Blocks.Any(item => item.Block.LocalSupport is not null)) return;
    lock (liveGate) {
      recent.AddFirst((request, sessionId, page, bytes));
      recentBytes += bytes;
      while ((recentBytes > RecentWindowBudget || recent.Count > 64) && recent.Last is { } oldest)
        RemoveRecent(oldest);
    }
  }

  private void RemoveRecent(LinkedListNode<(TranscriptFormatRequest Request, Guid SessionId, TranscriptMessagePage Page, int Bytes)> node) {
    recentBytes -= node.Value.Bytes;
    recent.Remove(node);
  }

  private void RemoveOpen(long order) {
    lock (liveGate)
      open.Remove(order);
  }

  internal void RetractSession(Guid sessionId) {
    lock (liveGate) {
      foreach (long order in open.Where(entry => entry.Value.SessionId == sessionId).Select(entry => entry.Key).ToArray())
        open.Remove(order);
      for (var node = recent.First; node is not null;) {
        var next = node.Next;
        if (node.Value.SessionId == sessionId)
          RemoveRecent(node);
        node = next;
      }
    }
    TryCache(() => {
      cache?.RetractSession(sessionId);
      return true;
    });
  }

  internal void RetractAll() {
    ForgetWindows();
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

  private void ForgetWindows() {
    lock (liveGate) {
      open.Clear();
      recent.Clear();
      recentBytes = 0;
    }
  }

  public void Dispose() {
    ForgetWindows();
    cache?.Dispose();
  }
}
