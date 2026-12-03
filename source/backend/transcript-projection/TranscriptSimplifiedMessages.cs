using System.Globalization;
using Urd.Core.MarkdownRendering;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.TranscriptProjection.Cache;

namespace Urd.Core.TranscriptProjection;

// The pilot projects whole committed messages. A large cache miss is admitted to
// one detached background lane; ordinary viewports never await that lane.
internal sealed class TranscriptSimplifiedMessages : IAsyncDisposable {
  internal const int RepresentationVersion = 10;
  private const long BackgroundThreshold = 32 * 1024;
  private const long DiskBudget = 256L * 1024 * 1024;
  private const int HotBytes = 2 * 1024 * 1024;
  private readonly MessageContentReader content;
  private readonly Action<Guid, bool, CancellationToken>? beforeFormatting;
  private readonly TranscriptCache? cache;
  private readonly TranscriptFormatScheduler formats = new();
  private readonly TranscriptExactQueue large;
  private readonly SemaphoreSlim viewports = new(8);
  private readonly Lock hotGate = new();
  private readonly LinkedList<(TranscriptExactKey Key, TranscriptMessagePage Page, int Bytes)> hot = new();
  private int hotBytes;

  internal TranscriptSimplifiedMessages(MessageContentReader content, string cachePath,
      Action<Guid, bool, CancellationToken>? beforeFormatting) {
    this.content = content;
    this.beforeFormatting = beforeFormatting;
    cache = TranscriptMessageProjection.TryCache(() => TranscriptCache.OpenRecovering(cachePath, RepresentationVersion, DiskBudget));
    large = new((key, cancellation) => Task.Factory.StartNew(() => FormatOnBackgroundThread(key, cancellation),
        cancellation, TaskCreationOptions.LongRunning, TaskScheduler.Default), Sweep);
  }

  internal event Action<TranscriptExactCompletion> ReadChanged {
    add => large.ReadChanged += value;
    remove => large.ReadChanged -= value;
  }

  internal long ReadVersion => large.Version;

  internal void Retract(Guid sessionId) => large.Retract(sessionId);

  internal async ValueTask<IDisposable> AdmitAsync(CancellationToken cancellation) {
    await viewports.WaitAsync(cancellation);
    return new ViewportLease(viewports);
  }

  internal async Task<TranscriptMessageRead> ReadAsync(Guid sessionId, TranscriptProjectionEntry row,
      TranscriptSourceAnchor? anchor, int limit, bool retry, CancellationToken cancellation) {
    var facts = row.Entry.Text!;
    var identity = new TranscriptMarkdownIdentity(row.Entry.Entry.EntryId, facts.From.Message.MessageId, row.Ordinal);
    var key = new TranscriptExactKey(sessionId, identity, facts, new(TranscriptMessageProjection.Offset(anchor), limit));
    long observed = large.Version;
    if (Find(key) is { } cached)
      return new(cached, ExactKey: key);
    if (row.Weight - 256 > BackgroundThreshold || facts.AvailableThrough.SegmentIndex - facts.From.SegmentIndex > 128) {
      var pending = large.Request(key, warm: false, retry, observed);
      if (pending is TranscriptWindowResult.Deferred && !facts.IsClosed && FindPrefix(key) is { } prefix)
        return new(prefix.Page, ExactKey: prefix.Key with { AllowAppend = true });
      return new(null, pending);
    }

    var request = new TranscriptFormatRequest(row.Ordinal, facts.AvailableThrough.SegmentIndex, facts.IsClosed,
        facts.FinalOutputCommitted, key.SimplifiedSeek!.Offset, limit);
    try {
      var page = await formats.RunAsync(request, token => Find(key) ?? Build(key, background: false, token),
          background: false, cancellation);
      return new(page, ExactKey: key);
    } catch (MarkdownAncestryLimitException) {
      return new(null, Unavailable(key, TranscriptProjectionErrorReason.BudgetExceeded));
    } catch (InvalidDataException) {
      return new(null, Unavailable(key, TranscriptProjectionErrorReason.FormatFailed));
    }
  }

  private TranscriptProjectionError? FormatOnBackgroundThread(TranscriptExactKey key, CancellationToken cancellation) {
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

  private TranscriptMessagePage Build(TranscriptExactKey key, bool background, CancellationToken cancellation) {
    cancellation.ThrowIfCancellationRequested();
    var fence = key with { AllowAppend = background };
    MessageContentExtent extent = content.CaptureSourceExtent(key.SessionId, key.Facts.From.Message, key.Facts);
    Validate(fence, extent);
    beforeFormatting?.Invoke(key.Identity.EntryId, background, cancellation);
    Validate(fence, extent);
    string source = TranscriptSourceAppend.ReadWhole(content, extent, cancellation);
    TranscriptCacheToken? generation = cache is null ? null : TranscriptMessageProjection.TryCache(() => cache.BeginMessage(cache.Open(Source(key))));
    try {
      var publication = generation is null ? null : new TranscriptCachePublication(cache!, generation);
      var seek = key.SimplifiedSeek!;
      var window = new MessageWindowBuilder(seek.Offset, seek.Limit, layoutOnly: true);
      foreach (var block in TranscriptMarkdownFormatter.FormatSimplified(source, key.Identity,
          localImages: key.Facts.From.Message.Role == MessageRole.Assistant, cancellation)) {
        cancellation.ThrowIfCancellationRequested();
        if (block.Kind != TranscriptMarkdownBlockKind.Markdown || block.Values.Any(value => value.Key is not null))
          throw new InvalidDataException("Simplified transcript blocks cannot depend on external metadata.");
        byte[] body = TranscriptMarkdownFormatter.Encode(block);
        window.Add(new(block, body.Length));
        publication?.Add(block, body);
      }
      Validate(fence, extent);
      bool published = publication?.Complete() == true;
      // The two databases never share a lock. Publication is only a hint with
      // this immutable source key; a postcheck drops a raced cache generation.
      Validate(fence, extent);
      var page = window.Finish();
      if (published) generation = null;
      Remember(key, page);
      return page;
    } finally {
      if (generation is { } abandoned)
        TranscriptMessageProjection.TryCache(() => cache!.AbandonMessage(abandoned));
    }
  }

  private void Validate(TranscriptExactKey key, MessageContentExtent extent) {
    if (!content.IsExactSourceCurrent(key, extent))
      throw new InvalidOperationException("The committed transcript source changed while formatting.");
  }

  private TranscriptMessagePage? Find(TranscriptExactKey key) {
    lock (hotGate) {
      for (var node = hot.First; node is not null; node = node.Next) {
        if (node.Value.Key != key) continue;
        hot.Remove(node);
        hot.AddFirst(node);
        return node.Value.Page;
      }
    }
    var seek = key.SimplifiedSeek!;
    return cache is not null && cache.TryRead(() => TranscriptMessageProjection.ReadCachedPage(cache, Source(key), key.Identity,
        seek.Offset, seek.Limit, selfContained: true), out var cached) ? cached : null;
  }

  private (TranscriptExactKey Key, TranscriptMessagePage Page)? FindPrefix(TranscriptExactKey requested) {
    lock (hotGate) {
      foreach (var slot in hot) {
        var key = slot.Key;
        if (key.SessionId == requested.SessionId && key.Identity == requested.Identity
            && key.Facts.From == requested.Facts.From && key.SimplifiedSeek == requested.SimplifiedSeek
            && !key.Facts.IsClosed && key.Facts.AvailableThrough.SegmentIndex < requested.Facts.AvailableThrough.SegmentIndex)
          return (key, slot.Page);
      }
      return null;
    }
  }

  private void Remember(TranscriptExactKey key, TranscriptMessagePage page) {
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

  private void Remove(LinkedListNode<(TranscriptExactKey Key, TranscriptMessagePage Page, int Bytes)> node) {
    hotBytes -= node.Value.Bytes;
    hot.Remove(node);
  }

  private void Sweep(Guid? sessionId) {
    lock (hotGate) {
      for (var node = hot.First; node is not null;) {
        var next = node.Next;
        if (sessionId is null || node.Value.Key.SessionId == sessionId)
          Remove(node);
        node = next;
      }
    }
    TranscriptMessageProjection.TryCache(() => {
      if (sessionId is { } session) cache?.RetractSession(session);
      else cache?.RetractAll();
      return true;
    });
  }

  private static TranscriptCacheSource Source(TranscriptExactKey key) {
    var facts = key.Facts;
    var message = facts.From.Message;
    return new(key.SessionId, key.Identity.EntryId, string.Create(CultureInfo.InvariantCulture,
        $"{MarkdownRenderIndex.PipelineVersion}:{message.ExecutionId:N}:{message.MessageId:N}:{message.HistoryRevision}:{key.EntryOrder}:{facts.From.SegmentIndex}:{facts.AvailableThrough.SegmentIndex}:{facts.IsClosed}:{facts.FinalOutputCommitted}"));
  }

  private static TranscriptWindowResult.Unavailable Unavailable(TranscriptExactKey key, TranscriptProjectionErrorReason reason) =>
      new(key, new(reason, false));

  public async ValueTask DisposeAsync() {
    try {
      await large.DisposeAsync();
      await formats.DisposeAsync();
    } finally {
      cache?.Dispose();
      viewports.Dispose();
    }
  }

  private sealed class ViewportLease(SemaphoreSlim permit) : IDisposable {
    public void Dispose() => permit.Release();
  }
}

internal sealed record TranscriptSimplifiedSeek(int? Offset, int Limit);
