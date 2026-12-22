using Urd.Core.MarkdownRendering;
using Urd.Core.Sessions;
using Urd.Core.Storage;

namespace Urd.Core.TranscriptProjection;

// Format whole committed messages. A large cache miss uses a serialized background
// lane so ordinary viewports do not await it.
internal sealed class TranscriptMessages : IAsyncDisposable {
  private const long BackgroundThreshold = 32 * 1024;
  // A viewport can straddle two large replies. Keep room for both boundary
  // pages plus ordinary rows, even when both replies have a seek index.
  private const int HotBytes = 24 * 1024 * 1024;
  internal const int MaximumEntryBytes = 11 * 1024 * 1024;
  private readonly MessageContentReader content;
  private readonly Action<Guid, bool, CancellationToken>? beforeFormatting;
  private readonly TranscriptFormatScheduler formats = new();
  private readonly TranscriptLargeFormatQueue large;
  private readonly SemaphoreSlim viewports = new(8);
  private readonly Lock hotGate = new();
  private readonly LinkedList<CachedMessage> hot = new();
  private int hotBytes;
  private long epoch;

  internal TranscriptMessages(MessageContentReader content, Action<Guid, bool, CancellationToken>? beforeFormatting) {
    this.content = content;
    this.beforeFormatting = beforeFormatting;
    large = new((key, cancellation) => Task.Factory.StartNew(() => FormatOnBackgroundThread(key, cancellation),
        cancellation, TaskCreationOptions.LongRunning, TaskScheduler.Default));
  }

  internal event Action<TranscriptProjectionCompletion> ReadChanged {
    add => large.ReadChanged += value;
    remove => large.ReadChanged -= value;
  }

  internal long ReadVersion => large.Version;

  internal async ValueTask<IDisposable> AdmitAsync(CancellationToken cancellation) {
    await viewports.WaitAsync(cancellation);
    return new ViewportLease(viewports);
  }

  internal async Task<TranscriptMessageRead> ReadAsync(Guid sessionId, TranscriptProjectionEntry row,
      TranscriptSourceAnchor? anchor, int limit, bool retry, CancellationToken cancellation, int before = 0) {
    var facts = row.Entry.Text!;
    var identity = new TranscriptMarkdownIdentity(row.Entry.Entry.EntryId, facts.From.Message.MessageId, row.Ordinal);
    var key = new TranscriptProjectionKey(sessionId, identity, facts, new(SeekOffset(anchor), limit, before));
    long observed = large.Version;
    if (Find(key) is { } cached)
      return new(cached, Source: key);
    if (row.SourceBytes > BackgroundThreshold || facts.AvailableThrough.SegmentIndex - facts.From.SegmentIndex > 128) {
      var pending = large.Request(key, retry, observed);
      if (pending is TranscriptWindowResult.Deferred && !facts.IsClosed && FindPrefix(key) is { } prefix)
        return new(prefix.Page, Source: prefix.Key with { AllowAppend = true });
      return new(null, pending);
    }

    var request = new TranscriptFormatRequest(row.Ordinal, facts.AvailableThrough.SegmentIndex, facts.IsClosed,
        facts.FinalOutputCommitted, key.Seek.Offset, limit, before);
    try {
      var page = await formats.RunAsync(request, token => Find(key) ?? Build(key, background: false, token),
          cancellation);
      return new(page, Source: key);
    } catch (MarkdownAncestryLimitException) {
      return new(null, Unavailable(TranscriptProjectionErrorReason.BudgetExceeded));
    } catch (InvalidDataException) {
      return new(null, Unavailable(TranscriptProjectionErrorReason.FormatFailed));
    }
  }

  private TranscriptProjectionError? FormatOnBackgroundThread(TranscriptProjectionKey key, CancellationToken cancellation) {
    Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
    try {
      _ = Find(key) ?? Build(key, background: true, cancellation);
      return null;
    } catch (Exception error) when (error is KeyNotFoundException or HistoryRevisionConflictException or InvalidOperationException) {
      return new(TranscriptProjectionErrorReason.Stale, true);
    } catch (MarkdownAncestryLimitException) {
      return new(TranscriptProjectionErrorReason.BudgetExceeded, false);
    } catch (InvalidDataException) {
      return new(TranscriptProjectionErrorReason.FormatFailed, false);
    }
  }

  private TranscriptMessagePage Build(TranscriptProjectionKey key, bool background, CancellationToken cancellation) {
    cancellation.ThrowIfCancellationRequested();
    long started;
    lock (hotGate) started = epoch;
    var fence = key with { AllowAppend = background };
    MessageContentExtent extent = content.CaptureSourceExtent(key.SessionId, key.Facts.From.Message, key.Facts);
    Validate(fence, extent);
    beforeFormatting?.Invoke(key.Identity.EntryId, background, cancellation);
    Validate(fence, extent);
    string source = TranscriptMessageSource.ReadWhole(content, extent, cancellation);
    var window = new MessageWindowBuilder<TranscriptMessageBlock>(key.Seek);
    var index = background && key.Facts.IsClosed ? new TranscriptMessageIndex() : null;
    foreach (var block in TranscriptMarkdownFormatter.Format(source, key.Identity,
        localImages: key.Facts.From.Message.Role == MessageRole.Assistant, cancellation)) {
      cancellation.ThrowIfCancellationRequested();
      if (block.Kind != TranscriptMarkdownBlockKind.Markdown || block.Values.Any(value => value.Key is not null))
        throw new InvalidDataException("Transcript blocks cannot depend on external metadata.");
      byte[] body = TranscriptMarkdownFormatter.Encode(block);
      window.Add(block.Order, block.Source.Start, new(block, body.Length));
      if (index is not null && !index.TryAdd(block.Source.Start, body))
        index = null;
    }
    Validate(fence, extent);
    var page = window.Finish(static block => block);
    Remember(started, key, page, index);
    return page;
  }

  private void Validate(TranscriptProjectionKey key, MessageContentExtent extent) {
    if (!content.IsProjectionSourceCurrent(key, extent))
      throw new InvalidOperationException("The committed transcript source changed while formatting.");
  }

  private TranscriptMessagePage? Find(TranscriptProjectionKey key) {
    CachedMessage? hit = null;
    lock (hotGate) {
      for (var node = hot.First; node is not null; node = node.Next) {
        var prior = node.Value;
        if (prior.Key.Identity != key.Identity || prior.Key.SessionId != key.SessionId || prior.Key.Facts != key.Facts)
          continue;
        if (prior.Key.Seek != key.Seek && prior.Index is null && (prior.Page.HasBefore || prior.Page.HasAfter))
          continue;
        hot.Remove(node);
        hot.AddFirst(node);
        hit = prior;
        break;
      }
    }
    if (hit is null || hit.Key.Seek == key.Seek)
      return hit?.Page;
    if (hit.Index is not null)
      return hit.Index.Read(key.Seek);

    var window = new MessageWindowBuilder<TranscriptMessageBlock>(key.Seek);
    foreach (var block in hit.Page.Blocks)
      window.Add(block.Block.Order, block.Block.Source.Start, block);
    return window.Finish(static block => block);
  }

  private static int? SeekOffset(TranscriptSourceAnchor? anchor) {
    if (anchor is null)
      return null;
    return anchor.Before && anchor.Utf8Offset > 0 ? anchor.Utf8Offset - 1 : anchor.Utf8Offset;
  }

  private (TranscriptProjectionKey Key, TranscriptMessagePage Page)? FindPrefix(TranscriptProjectionKey requested) {
    lock (hotGate) {
      foreach (var slot in hot) {
        var key = slot.Key;
        if (key.SessionId == requested.SessionId && key.Identity == requested.Identity
            && key.Facts.From == requested.Facts.From && key.Seek == requested.Seek
            && !key.Facts.IsClosed && key.Facts.AvailableThrough.SegmentIndex < requested.Facts.AvailableThrough.SegmentIndex)
          return (key, slot.Page);
      }
      return null;
    }
  }

  private sealed record CachedMessage(TranscriptProjectionKey Key, TranscriptMessagePage Page,
      TranscriptMessageIndex? Index, int Bytes);

  private void Remember(long started, TranscriptProjectionKey key, TranscriptMessagePage page, TranscriptMessageIndex? index) {
    // Even a 192-block deferred page (16 KiB/block × 3) fits without its index.
    int bytes = page.Blocks.Sum(block => block.Bytes) * 3;
    if ((!page.HasBefore && !page.HasAfter) || (index is not null && bytes + index.Bytes > MaximumEntryBytes))
      index = null;
    bytes += index?.Bytes ?? 0;
    lock (hotGate) {
      if (started != epoch) return;
      RemoveWhere(item => item.Key.SessionId == key.SessionId && item.Key.Identity == key.Identity
          && (item.Key.Facts != key.Facts || item.Key == key || index is not null));
      hot.AddFirst(new CachedMessage(key, page, index, bytes));
      hotBytes += bytes;
      while ((hotBytes > HotBytes || hot.Count > 256) && hot.Last is { } oldest) {
        hotBytes -= oldest.Value.Bytes;
        hot.RemoveLast();
      }
    }
  }

  internal void Retract(Guid sessionId) {
    lock (hotGate) {
      epoch++;
      RemoveWhere(item => item.Key.SessionId == sessionId);
    }
  }

  private void RemoveWhere(Predicate<CachedMessage> matches) {
    for (var node = hot.First; node is not null;) {
      var next = node.Next;
      if (matches(node.Value)) {
        hotBytes -= node.Value.Bytes;
        hot.Remove(node);
      }
      node = next;
    }
  }

  private static TranscriptWindowResult.Unavailable Unavailable(TranscriptProjectionErrorReason reason) =>
      new(new(reason, false));

  public async ValueTask DisposeAsync() {
    try {
      await large.DisposeAsync();
      await formats.DisposeAsync();
    } finally {
      viewports.Dispose();
    }
  }

  private sealed class ViewportLease(SemaphoreSlim permit) : IDisposable {
    public void Dispose() => permit.Release();
  }
}
