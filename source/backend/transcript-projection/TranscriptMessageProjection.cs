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
  private readonly Action<Guid, bool, CancellationToken>? beforeFormatting;
  private readonly Lock liveGate = new();
  private readonly Dictionary<long, TranscriptOpenMessage> open = new();
  private readonly LinkedList<(TranscriptFormatRequest Request, Guid SessionId, TranscriptMessagePage Page, int Bytes)> recent = new();
  private int recentBytes;

  internal TranscriptMessageProjection(MessageContentReader content, string cachePath,
      TranscriptFormatScheduler formats, Action<Guid, bool, CancellationToken>? beforeFormatting) {
    this.content = content;
    this.formats = formats;
    this.beforeFormatting = beforeFormatting;
    cache = TryCache(() => TranscriptCache.OpenRecovering(cachePath, TranscriptMarkdownFormatter.RepresentationVersion));
  }

  internal Task<TranscriptMessagePage> ReadAsync(Guid sessionId, TranscriptProjectionEntry row,
      TranscriptSourceAnchor? anchor, int limit, CancellationToken cancellation, bool background = false) {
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
    if (facts.IsClosed && (FindRecent(request) ?? ReadSettled(source, identity, anchor, limit)) is { } warm)
      return Task.FromResult(warm);
    return ReadOrRebuildAsync(sessionId, facts, identity, source, request, anchor, background, cancellation);
  }

  private async Task<TranscriptMessagePage> ReadOrRebuildAsync(Guid sessionId, TranscriptTextFacts facts,
      TranscriptMarkdownIdentity identity, TranscriptCacheSource source, TranscriptFormatRequest request,
      TranscriptSourceAnchor? anchor, bool background, CancellationToken cancellation) {
    try {
      return await formats.RunAsync(request, token => Format(sessionId, facts, identity, source, request, anchor, token),
          background, cancellation);
    } catch (TranscriptSettlementRebuildException) {
      // The first job relinquishes the per-entry lane. An exact rebuild
      // can join or outrank speculative work without using the foreground lane.
      return await formats.RunAsync(request with { RebuildSettlement = true },
          token => RebuildSettlement(sessionId, facts, identity, source, request, anchor, token),
          background, cancellation);
    }
  }

  private TranscriptMessagePage Format(Guid sessionId, TranscriptTextFacts facts, TranscriptMarkdownIdentity identity,
      TranscriptCacheSource source, TranscriptFormatRequest request, TranscriptSourceAnchor? anchor,
      CancellationToken cancellation) {
    cancellation.ThrowIfCancellationRequested();
    // Another request for this message may have published while this one was queued.
    if (facts.IsClosed && (FindRecent(request) ?? ReadSettled(source, identity, anchor, request.Limit)) is { } warm)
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
    var window = TranscriptMarkdownFormatter.TryReadStored(TranscriptSourceAppend.Read(content, extent, cancellation),
        identity, request.Offset, request.Limit, localImages, cancellation, deferUnprovedSettlement: true)
        ?? throw new TranscriptSettlementRebuildException();
    content.ValidateSourceExtent(extent);
    cancellation.ThrowIfCancellationRequested();
    var page = new TranscriptMessagePage(window.Blocks.Select(block => new TranscriptMessageBlock(block,
        TranscriptMarkdownFormatter.Encode(block).Length)).ToArray(), window.HasBefore, window.HasAfter);
    Remember(request, sessionId, page);
    if (cache is not null) {
      var complete = request with { Offset = null, Limit = 1, CompleteCache = true };
      formats.TryWarm(complete, token => WarmCache(sessionId, facts, identity, source, request, token));
    }
    return page;
  }

  private TranscriptMessagePage WarmCache(Guid sessionId, TranscriptTextFacts facts, TranscriptMarkdownIdentity identity,
      TranscriptCacheSource source, TranscriptFormatRequest request, CancellationToken cancellation) {
    cancellation.ThrowIfCancellationRequested();
    if (ReadSettled(source, identity, null, 1) is { } warm)
      return warm;
    beforeFormatting?.Invoke(identity.EntryId, true, cancellation);
    var token = cache is null ? null : TryCache(() => cache.Open(source));
    if (token is null)
      return new([], false, false);
    if (FindRecent(request) is not { HasBefore: false, HasAfter: false } complete)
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
    } catch (TranscriptSettlementRebuildException) {
      throw; // Keep the live marker, not the oversized suffix.
    } catch {
      RemoveOpen(order);
      throw;
    }
  }

  private TranscriptMessagePage? ReadSettled(TranscriptCacheSource source, TranscriptMarkdownIdentity identity,
      TranscriptSourceAnchor? anchor, int limit) {
    if (cache is null || TryCache(() => cache.Find(source)) is not { } token)
      return null;
    int? offset = Offset(anchor);
    int? total = TryCache(() => cache.TotalBlocks(token));
    if (total == 0)
      return new([], false, false);
    if (total > 0) {
      var records = TryCache(() => cache.Read(token, offset, limit + 1));
      if (records is { Count: > 0 } && Covers(records, total.Value, limit + 1, fromTail: offset is null)
          && TryCache(() => cache.ReadLayouts(token, records[0].Order, records[^1].Order + 1)) is { } layouts
          && TryCache(() => Decode(records, layouts, identity)) is { } blocks)
        return Page(blocks, anchor, limit);
    }
    return null;
  }

  private TranscriptMessagePage Build(Guid sessionId, TranscriptTextFacts facts, TranscriptMarkdownIdentity identity,
      TranscriptSourceAnchor? anchor, int limit, TranscriptCacheToken? token, CancellationToken cancellation) {
    MessageContentExtent extent = content.CaptureSourceExtent(sessionId, facts.From.Message, facts);
    bool localImages = facts.From.Message.Role == MessageRole.Assistant;
    var window = new MessageWindowBuilder(Offset(anchor), limit);
    var publication = Begin(token);
    if (!TryBuildWithCheckpoints()) {
      if (token is null) throw new TranscriptSettlementRebuildException();
      // A partial cache generation never authorizes a read. Restart it before
      // replaying an extent whose dependencies the settler cannot prove.
      window = new(Offset(anchor), limit);
      publication = publication?.Restart();
      var source = TranscriptSourceAppend.ReadWhole(content, extent, cancellation);
      foreach (var block in TranscriptMarkdownFormatter.FormatRebuild(source, identity, localImages, cancellation))
        Add(block);
    }
    content.ValidateSourceExtent(extent);
    publication?.Complete();
    if (window.HasReferenceGap) {
      if (token is null) throw new TranscriptSettlementRebuildException();
      if (ReadSettled(token.Source, identity, anchor, limit) is { } cached) return cached;
      var rebuilt = TranscriptMarkdownFormatter.ReadWholeWindow(TranscriptSourceAppend.ReadWhole(content, extent, cancellation),
          identity, Offset(anchor), limit, localImages, cancellation);
      content.ValidateSourceExtent(extent);
      return new(rebuilt.Blocks.Select(TranscriptMessageBlock.Encode).ToArray(), rebuilt.HasBefore, rebuilt.HasAfter);
    }
    return window.Finish();

    bool TryBuildWithCheckpoints() {
      try {
        return TranscriptMarkdownFormatter.TrySettle(TranscriptSourceAppend.Read(content, extent, cancellation),
            identity, localImages, block => Add(TranscriptMarkdownFormatter.Stamp(block)), ApplyLayout, cancellation,
            beginRevision: BeginRevision, deferUnprovedSettlement: true);
      } catch (TranscriptSettlementRebuildException) when (token is not null) {
        // A speculative cache fill already owns the background lane, but still
        // must not expand references inside the checkpoint attempt.
        return false;
      }
    }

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
      byte[] body = TranscriptMarkdownFormatter.Encode(block);
      window.Add(new(block, body.Length));
      publication?.Add(block, body);
    }
  }

  private TranscriptMessagePage RebuildSettlement(Guid sessionId, TranscriptTextFacts facts, TranscriptMarkdownIdentity identity,
      TranscriptCacheSource source, TranscriptFormatRequest request, TranscriptSourceAnchor? anchor, CancellationToken cancellation) {
    cancellation.ThrowIfCancellationRequested();
    if ((FindRecent(request) ?? (facts.IsClosed ? ReadSettled(source, identity, anchor, request.Limit) : null)) is { } warm)
      return warm;
    beforeFormatting?.Invoke(identity.EntryId, true, cancellation);
    MessageContentExtent extent = content.CaptureSourceExtent(sessionId, facts.From.Message, facts);
    bool localImages = facts.From.Message.Role == MessageRole.Assistant;
    var text = TranscriptSourceAppend.ReadWhole(content, extent, cancellation);
    var token = facts.IsClosed && cache is not null ? TryCache(() => cache.Open(source)) : null;
    var publication = Begin(token);
    var page = publication is null
        ? ReadWholePage(text, identity, request, localImages, cancellation)
        : ReplayForPublication(publication, text, identity, request, localImages, cancellation);
    content.ValidateSourceExtent(extent);
    publication?.Complete();
    if (facts.IsClosed) RemoveOpen(identity.EntryOrder);
    Remember(request, sessionId, page);
    return page;
  }

  private static TranscriptMessagePage ReadWholePage(string text, TranscriptMarkdownIdentity identity,
      TranscriptFormatRequest request, bool localImages, CancellationToken cancellation) {
    var rebuilt = TranscriptMarkdownFormatter.ReadWholeWindow(text, identity, request.Offset, request.Limit, localImages, cancellation);
    return new(rebuilt.Blocks.Select(TranscriptMessageBlock.Encode).ToArray(), rebuilt.HasBefore, rebuilt.HasAfter);
  }

  private static TranscriptMessagePage ReplayForPublication(TranscriptCachePublication publication, string text,
      TranscriptMarkdownIdentity identity, TranscriptFormatRequest request, bool localImages, CancellationToken cancellation) {
    var window = new MessageWindowBuilder(request.Offset, request.Limit);
    foreach (var block in TranscriptMarkdownFormatter.FormatRebuild(text, identity, localImages, cancellation)) {
      var body = TranscriptMarkdownFormatter.Encode(block);
      window.Add(new(block, body.Length));
      publication.Add(block, body);
    }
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
      IReadOnlyList<TranscriptMarkdownListLayout> layouts, TranscriptMarkdownIdentity identity) => records.Select(record => {
        TranscriptMarkdownBlock block = TranscriptMarkdownFormatter.Decode(record.Body);
        if (block.Id != record.BlockId || block.Identity != identity || block.ContentStamp != record.ContentStamp
            || block.Source.Start != record.SourceStart || block.Source.End != record.SourceEnd
            || record.Anchorable != (block.Kind == TranscriptMarkdownBlockKind.Markdown))
          throw new InvalidDataException("A cached transcript block does not match its manifest.");
        // Packs retain their immutable bodies when a preceding reference root
        // changes size. The generation-fenced manifest supplies current rank.
        var projected = new TranscriptMessageBlock(block, record.Body.Length).Rerank(record.Order);
        foreach (var layout in layouts)
          projected = projected.Apply(layout);
        return projected;
      }).ToArray();

  private static int? Offset(TranscriptSourceAnchor? anchor) {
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
