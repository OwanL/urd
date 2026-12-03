using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.TranscriptProjection.Cache;

namespace Urd.Core.TranscriptProjection;

// Exact packs use an isolated disposable partition. Their SQLite writes and
// completion scans cannot hold the ordinary cache lock. Exact reads use a
// non-waiting probe, including while a different exact generation is committing.
internal sealed class TranscriptExactProjection : IAsyncDisposable {
  private const long DiskBudget = 64L * 1024 * 1024;
  private readonly MessageContentReader content;
  private readonly string path;
  private readonly ITranscriptExactRebuild? worker;
  private readonly Lock wakeGate = new();
  private TranscriptCache? cache;
  private Task? cacheWake;

  internal TranscriptExactProjection(MessageContentReader content, string path, ITranscriptExactRebuild? worker) {
    this.content = content;
    this.path = path;
    this.worker = worker;
    cache = OpenCache();
    Queue = new(RebuildAsync, Retract);
  }

  internal TranscriptExactQueue Queue { get; }

  internal TranscriptMessagePage? Read(TranscriptExactKey key, TranscriptSourceAnchor? anchor, int limit, out bool busy) {
    busy = false;
    var current = Volatile.Read(ref cache);
    if (current is null)
      return null;
    busy = !current.TryRead(() => TranscriptMessageProjection.ReadSettled(current, Source(key), key.Identity, anchor, limit),
        out var page);
    return page;
  }

  internal void WakeWhenReadable() {
    if (Volatile.Read(ref cache) is not { } current)
      return;
    lock (wakeGate) {
      // One waiter per cache. Nothing on a viewport path waits behind pack writes,
      // and a held next worker cannot hide an already published earlier generation.
      cacheWake ??= Task.Run(() => {
        current.WaitForReadTurn();
        lock (wakeGate) cacheWake = null;
        Queue.NotifyCacheReadable();
      }, CancellationToken.None);
    }
  }

  private async Task<TranscriptProjectionError?> RebuildAsync(TranscriptExactKey key, CancellationToken cancellation) {
    if (worker is null)
      return Error(TranscriptProjectionErrorReason.WorkerUnavailable);
    var target = cache;
    if (target is null) {
      target = OpenCache(); // A transient open failure can be retried off the request path.
      if (target is null)
        return Error(TranscriptProjectionErrorReason.CacheUnavailable);
      Volatile.Write(ref cache, target);
    }

    MessageContentExtent extent;
    try {
      extent = content.CaptureSourceExtent(key.SessionId, key.Facts.From.Message, key.Facts);
      if (!content.IsExactSourceCurrent(key, extent))
        return Error(TranscriptProjectionErrorReason.Stale);
    } catch (Exception error) when (IsRetraction(error)) {
      return Error(TranscriptProjectionErrorReason.Stale);
    }

    var source = Source(key);
    var generation = TranscriptMessageProjection.TryCache(() => target.BeginMessage(target.Open(source)));
    if (generation is null)
      return Error(TranscriptProjectionErrorReason.CacheUnavailable);
    var publication = new TranscriptCachePublication(target, generation);
    bool published = false;
    try {
      var result = await worker.RunAsync(extent, key.Identity, Accept, cancellation);
      cancellation.ThrowIfCancellationRequested();
      if (publication.Failed)
        return Error(TranscriptProjectionErrorReason.CacheUnavailable);
      if (result != TranscriptExactRebuildResult.Succeeded)
        return Error(Reason(result));

      // No durable database or queue lock crosses disk writes. This key can
      // only be read for the identical ordinal, revision, extent and closure.
      // Readers reauthorize it in their final source snapshot even if a source
      // change races Complete. The postcheck drops raced publications as well.
      if (!content.IsExactSourceCurrent(key, extent))
        return Error(TranscriptProjectionErrorReason.Stale);
      if (!publication.Complete())
        return Error(TranscriptProjectionErrorReason.CacheUnavailable);
      if (!content.IsExactSourceCurrent(key, extent))
        return Error(TranscriptProjectionErrorReason.Stale);
      published = true;
      return null;
    } catch (IOException) when (publication.Failed) {
      return Error(TranscriptProjectionErrorReason.CacheUnavailable);
    } catch (Exception error) when (error is KeyNotFoundException or HistoryRevisionConflictException) {
      return Error(TranscriptProjectionErrorReason.Stale);
    } finally {
      if (!published)
        TranscriptMessageProjection.TryCache(() => target.AbandonMessage(generation));
    }

    void Accept(TranscriptMarkdownBlock block, byte[] encoded) {
      cancellation.ThrowIfCancellationRequested();
      publication.Add(block, encoded);
      if (publication.Failed)
        throw new IOException("The unpublished exact transcript pack could not be written.");
    }
  }

  private static bool IsRetraction(Exception error) => error is KeyNotFoundException or HistoryRevisionConflictException
      or InvalidOperationException and not ObjectDisposedException;

  private static TranscriptProjectionErrorReason Reason(TranscriptExactRebuildResult result) => result switch {
    TranscriptExactRebuildResult.Stale => TranscriptProjectionErrorReason.Stale,
    TranscriptExactRebuildResult.BudgetExceeded => TranscriptProjectionErrorReason.BudgetExceeded,
    TranscriptExactRebuildResult.Unavailable => TranscriptProjectionErrorReason.WorkerUnavailable,
    _ => TranscriptProjectionErrorReason.WorkerFailed,
  };

  private static TranscriptProjectionError Error(TranscriptProjectionErrorReason reason) => new(reason, Retryable: true);

  private static TranscriptCacheSource Source(TranscriptExactKey key) {
    var facts = key.Facts;
    var message = facts.From.Message;
    // Include the immutable row ordinal and exact committed extent in the
    // manifest namespace. Writing a newer prefix cannot destroy the prior pack.
    string stamp = string.Create(CultureInfo.InvariantCulture,
        $"{message.ExecutionId:N}:{message.MessageId:N}:{(int)message.Role}:{message.HistoryRevision}:{key.EntryOrder}:{facts.From.SegmentIndex}:{facts.AvailableThrough.SegmentIndex}:{facts.IsClosed}:{facts.FinalOutputCommitted}");
    var digest = SHA256.HashData(Encoding.UTF8.GetBytes(stamp));
    return new(key.SessionId, new Guid(digest.AsSpan(0, 16)), stamp);
  }

  private TranscriptCache? OpenCache() => TranscriptMessageProjection.TryCache(() => TranscriptCache.OpenRecovering(path,
      TranscriptMarkdownFormatter.RepresentationVersion, DiskBudget));

  private void Retract(Guid? sessionId) => TranscriptMessageProjection.TryCache(() => {
    if (sessionId is { } session)
      cache?.RetractSession(session);
    else
      cache?.RetractAll();
    return true;
  });

  public async ValueTask DisposeAsync() {
    try {
      await Queue.DisposeAsync();
    } finally {
      Task? wake;
      lock (wakeGate) wake = cacheWake;
      if (wake is not null)
        await wake;
      cache?.Dispose();
    }
  }
}
