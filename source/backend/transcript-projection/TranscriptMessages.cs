using System.Globalization;
using Urd.Core.MarkdownRendering;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.TranscriptProjection.Cache;

namespace Urd.Core.TranscriptProjection;

// Format whole committed messages. A large cache miss uses a serialized background
// lane so ordinary viewports do not await it.
internal sealed class TranscriptMessages : IAsyncDisposable {
  private const long BackgroundThreshold = 32 * 1024;
  private const long DiskBudget = 256L * 1024 * 1024;
  private const int HotBytes = 2 * 1024 * 1024;
  private const int PendingBytesLimit = 4 * 1024 * 1024;
  private const int PendingBlocksLimit = 4096;
  private const int PendingMessagesLimit = 64;
  private readonly MessageContentReader content;
  private readonly Action<Guid, bool, CancellationToken>? beforeFormatting;
  private readonly TranscriptCache? cache;
  private readonly TranscriptFormatScheduler formats = new();
  private readonly TranscriptLargeFormatQueue large;
  private readonly SemaphoreSlim viewports = new(8);
  private readonly Lock hotGate = new();
  private readonly LinkedList<(TranscriptProjectionKey Key, TranscriptMessagePage Page, int Bytes)> hot = new();
  private int hotBytes;
  private readonly Lock writeGate = new();
  private readonly Queue<PendingMessage> writes = new();
  private readonly HashSet<Guid> retractions = new();
  private Task? writer;
  private int pendingBytes, pendingBlocks, pendingMessages;
  private long writeEpoch;
  private long? backgroundEpoch;
  private bool retractAll, sweepRunning, cacheDisabled, stopping;

  internal TranscriptMessages(MessageContentReader content, string cachePath,
      Action<Guid, bool, CancellationToken>? beforeFormatting) {
    this.content = content;
    this.beforeFormatting = beforeFormatting;
    cache = TranscriptCache.TryCache(() => TranscriptCache.OpenRecovering(cachePath, TranscriptProjectionReader.FormatterVersion, DiskBudget));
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
    lock (writeGate) backgroundEpoch = writeEpoch;
    try {
      _ = Find(key) ?? Build(key, background: true, cancellation);
      return null;
    } catch (Exception error) when (error is KeyNotFoundException or HistoryRevisionConflictException or InvalidOperationException) {
      return new(TranscriptProjectionErrorReason.Stale, true);
    } catch (MarkdownAncestryLimitException) {
      return new(TranscriptProjectionErrorReason.BudgetExceeded, false);
    } catch (InvalidDataException) {
      return new(TranscriptProjectionErrorReason.FormatFailed, false);
    } finally {
      lock (writeGate) backgroundEpoch = null;
    }
  }

  private TranscriptMessagePage Build(TranscriptProjectionKey key, bool background, CancellationToken cancellation) {
    cancellation.ThrowIfCancellationRequested();
    long epoch;
    lock (writeGate) epoch = writeEpoch;
    var fence = key with { AllowAppend = background };
    MessageContentExtent extent = content.CaptureSourceExtent(key.SessionId, key.Facts.From.Message, key.Facts);
    Validate(fence, extent);
    beforeFormatting?.Invoke(key.Identity.EntryId, background, cancellation);
    Validate(fence, extent);
    string source = TranscriptMessageSource.ReadWhole(content, extent, cancellation);
    TranscriptCacheToken? generation = !background || cache is null ? null : TranscriptCache.TryCache(() => cache.BeginMessage(cache.Open(Source(key))));
    var staged = !background && cache is not null ? ReserveMessage(key, extent, epoch) : null;
    try {
      var publication = generation is null ? null : new TranscriptCachePublication(cache!, generation);
      var seek = key.Seek;
      var window = new MessageWindowBuilder(seek.Offset, seek.Limit, seek.Before);
      foreach (var block in TranscriptMarkdownFormatter.Format(source, key.Identity,
          localImages: key.Facts.From.Message.Role == MessageRole.Assistant, cancellation)) {
        cancellation.ThrowIfCancellationRequested();
        if (block.Kind != TranscriptMarkdownBlockKind.Markdown || block.Values.Any(value => value.Key is not null))
          throw new InvalidDataException("Simplified transcript blocks cannot depend on external metadata.");
        byte[] body = TranscriptMarkdownFormatter.Encode(block);
        window.Add(new(block, body.Length));
        publication?.Add(block, body);
        if (staged is not null && !Stage(staged, block, body)) {
          Release(staged);
          staged = null;
        }
      }
      Validate(fence, extent);
      bool published = publication?.Complete() == true;
      // The two databases never share a lock. Publication is only a hint with
      // this immutable source key; a postcheck drops a raced cache generation.
      Validate(fence, extent);
      var page = window.Finish();
      lock (writeGate) {
        if (epoch == writeEpoch) {
          if (published) generation = null;
          Remember(key, page);
        }
      }
      if (staged is not null) {
        Enqueue(staged);
        staged = null;
      }
      return page;
    } finally {
      if (staged is not null) Release(staged);
      if (generation is { } abandoned && !TranscriptCache.TryCache(() => { cache!.AbandonMessage(abandoned); return true; })) {
        lock (writeGate) cacheDisabled = true;
      }
    }
  }

  private void Validate(TranscriptProjectionKey key, MessageContentExtent extent) {
    if (!content.IsProjectionSourceCurrent(key, extent))
      throw new InvalidOperationException("The committed transcript source changed while formatting.");
  }

  private TranscriptMessagePage? Find(TranscriptProjectionKey key) {
    lock (hotGate) {
      for (var node = hot.First; node is not null; node = node.Next) {
        if (node.Value.Key != key) continue;
        hot.Remove(node);
        hot.AddFirst(node);
        return node.Value.Page;
      }
    }
    lock (writeGate) {
      // A sweep can finish before an older large formatter abandons its generation.
      if (retractAll || retractions.Count != 0 || sweepRunning || cacheDisabled || pendingMessages != 0
          || (backgroundEpoch is { } epoch && epoch != writeEpoch)) return null;
    }
    return cache is not null && cache.TryRead(() => ReadCachedPage(cache, key), out var cached) ? cached : null;
  }

  private static TranscriptMessagePage? ReadCachedPage(TranscriptCache cache, TranscriptProjectionKey key) {
    if (TranscriptCache.TryCache(() => cache.Find(Source(key))) is not { } token)
      return null;
    int? total = TranscriptCache.TryCache(() => cache.TotalLayoutBlocks(token));
    if (total is null)
      return null;
    if (total == 0)
      return new([], false, false);
    var seek = key.Seek;
    bool tail = seek.Offset is null;
    var records = TranscriptCache.TryCache(() => cache.ReadLayout(token, seek.Offset, seek.Limit + 1, seek.Before));
    if (records is not { Count: > 0 } || records[0].LayoutOrder is not int first || first < 0
        || records[^1].LayoutOrder is not int last || last >= total || last - first + 1 != records.Count
        || (tail ? last != total - 1 || records.Count != Math.Min(total.Value, seek.Limit + 1)
            : records.Count != Math.Min(total.Value - first, seek.Limit + 1)))
      return null;
    for (int index = 0; index < records.Count; index++) {
      if (records[index].LayoutOrder != first + index || records[index].Order != first + index)
        return null;
    }
    return TranscriptCache.TryCache(() => {
      var blocks = (tail ? records.TakeLast(seek.Limit) : records.Take(seek.Limit)).Select(record => {
        var block = TranscriptMarkdownFormatter.Decode(record.Body);
        if (block.Id != record.BlockId || block.Identity != key.Identity || block.ContentStamp != record.ContentStamp
            || block.Source.Start != record.SourceStart || block.Source.End != record.SourceEnd || block.Order != record.Order
            || block.Kind != TranscriptMarkdownBlockKind.Markdown || block.Values.Any(value => value.Key is not null))
          throw new InvalidDataException("A cached transcript block does not match its manifest.");
        return new TranscriptMessageBlock(block, record.Body.Length);
      }).ToArray();
      return new TranscriptMessagePage(blocks, blocks[0].Block.Order > 0, blocks[^1].Block.Order < total - 1);
    });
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

  private void Remember(TranscriptProjectionKey key, TranscriptMessagePage page) {
    int bytes = page.Blocks.Sum(block => block.Bytes) * 3;
    if (bytes > HotBytes) return;
    lock (hotGate) {
      for (var node = hot.First; node is not null;) {
        var next = node.Next;
        var prior = node.Value.Key;
        if (prior.EntryOrder == key.EntryOrder && (prior.Facts != key.Facts || prior == key))
          Remove(node);
        node = next;
      }
      hot.AddFirst((key, page, bytes));
      hotBytes += bytes;
      while ((hotBytes > HotBytes || hot.Count > 64) && hot.Last is { } oldest)
        Remove(oldest);
    }
  }

  private void Remove(LinkedListNode<(TranscriptProjectionKey Key, TranscriptMessagePage Page, int Bytes)> node) {
    hotBytes -= node.Value.Bytes;
    hot.Remove(node);
  }

  // The commit callback evicts bounded hot data and queues disk cleanup.
  internal void Retract(Guid sessionId) {
    lock (writeGate) {
      if (stopping) return;
      writeEpoch++;
      lock (hotGate) {
        for (var node = hot.First; node is not null;) {
          var next = node.Next;
          if (node.Value.Key.SessionId == sessionId)
            Remove(node);
          node = next;
        }
      }
      if (retractions.Count >= 16) {
        retractAll = true;
        retractions.Clear();
      } else if (!retractAll) {
        retractions.Add(sessionId);
      }
      StartWriter();
    }
  }

  // Include active builders and the writer in the budget, not just the queue.
  private PendingMessage? ReserveMessage(TranscriptProjectionKey key, MessageContentExtent extent, long epoch) {
    lock (writeGate) {
      if (stopping || cacheDisabled || epoch != writeEpoch || pendingMessages == PendingMessagesLimit) return null;
      pendingMessages++;
      return new(key, extent, epoch);
    }
  }

  private bool Stage(PendingMessage message, TranscriptMarkdownBlock block, byte[] body) {
    int bytes = checked(body.Length * 3 + 512);
    lock (writeGate) {
      if (stopping || message.Epoch != writeEpoch || pendingBlocks == PendingBlocksLimit
          || bytes > PendingBytesLimit - pendingBytes) return false;
      pendingBytes += bytes;
      pendingBlocks++;
      message.Bytes += bytes;
      message.Blocks.Add((block, body));
      return true;
    }
  }

  private void Release(PendingMessage message) {
    lock (writeGate) {
      pendingBytes -= message.Bytes;
      pendingBlocks -= message.Blocks.Count;
      pendingMessages--;
    }
  }

  private void Enqueue(PendingMessage message) {
    lock (writeGate) {
      if (stopping || message.Epoch != writeEpoch) {
        Release(message);
        return;
      }
      writes.Enqueue(message);
      StartWriter();
    }
  }

  private void StartWriter() {
    if (writer is null) writer = Task.Run(WritePending);
  }

  private void WritePending() {
    while (true) {
      PendingMessage? message;
      Guid?[] sessions;
      lock (writeGate) {
        sessions = retractAll ? [null] : retractions.Select(session => (Guid?)session).ToArray();
        retractAll = false;
        retractions.Clear();
        sweepRunning = sessions.Length != 0;
        message = sessions.Length == 0 && writes.Count > 0 ? writes.Dequeue() : null;
        if (sessions.Length == 0 && message is null) {
          writer = null;
          return;
        }
      }
      if (sessions.Length != 0) {
        bool swept = TranscriptCache.TryCache(() => {
          foreach (Guid? session in sessions) {
            if (session is { } id) cache?.RetractSession(id);
            else cache?.RetractAll();
          }
          return true;
        });
        lock (writeGate) {
          if (!swept) cacheDisabled = true;
          sweepRunning = false;
        }
        continue;
      }
      try {
        TranscriptCache.TryCache(() => { Publish(message!); return true; });
      } finally {
        Release(message!);
      }
    }
  }

  private void Publish(PendingMessage message) {
    TranscriptCacheToken? generation = null;
    try {
      lock (writeGate) {
        if (cacheDisabled || message.Epoch != writeEpoch) return;
      }
      Validate(message.Key, message.Extent);
      generation = TranscriptCache.TryCache(() => cache!.BeginMessage(cache.Open(Source(message.Key))));
      if (generation is null) return;
      var publication = new TranscriptCachePublication(cache!, generation);
      foreach (var (block, body) in message.Blocks) publication.Add(block, body);
      Validate(message.Key, message.Extent);
      bool published = publication.Complete();
      Validate(message.Key, message.Extent);
      lock (writeGate) {
        if (message.Epoch != writeEpoch) return;
      }
      if (published) generation = null;
    } catch (Exception error) when (error is KeyNotFoundException or HistoryRevisionConflictException or InvalidOperationException) {
      // Source changes turn a queued publication into a cache miss.
    } finally {
      if (generation is not null && !TranscriptCache.TryCache(() => { cache!.AbandonMessage(generation); return true; })) {
        lock (writeGate) cacheDisabled = true;
      }
    }
  }

  private sealed class PendingMessage(TranscriptProjectionKey key, MessageContentExtent extent, long epoch) {
    internal TranscriptProjectionKey Key { get; } = key;
    internal MessageContentExtent Extent { get; } = extent;
    internal long Epoch { get; } = epoch;
    internal List<(TranscriptMarkdownBlock Block, byte[] Body)> Blocks { get; } = [];
    internal int Bytes { get; set; }
  }

  private static TranscriptCacheSource Source(TranscriptProjectionKey key) {
    var facts = key.Facts;
    var message = facts.From.Message;
    return new(key.SessionId, key.Identity.EntryId, string.Create(CultureInfo.InvariantCulture,
        $"{MarkdownParser.PipelineVersion}:{message.ExecutionId:N}:{message.MessageId:N}:{message.HistoryRevision}:{key.EntryOrder}:{facts.From.SegmentIndex}:{facts.AvailableThrough.SegmentIndex}:{facts.IsClosed}:{facts.FinalOutputCommitted}"));
  }

  private static TranscriptWindowResult.Unavailable Unavailable(TranscriptProjectionErrorReason reason) =>
      new(new(reason, false));

  public async ValueTask DisposeAsync() {
    try {
      await large.DisposeAsync();
      await formats.DisposeAsync();
      Task? pending;
      lock (writeGate) {
        stopping = true;
        pending = writer;
      }
      if (pending is not null) await pending;
    } finally {
      cache?.Dispose();
      viewports.Dispose();
    }
  }

  private sealed class ViewportLease(SemaphoreSlim permit) : IDisposable {
    public void Dispose() => permit.Release();
  }
}
