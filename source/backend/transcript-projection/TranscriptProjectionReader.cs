using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using Urd.Core.Sessions;
using Urd.Core.Storage;

namespace Urd.Core.TranscriptProjection;

// Explicitly opt-in; no existing route, execution or UI depends on this projection.
internal sealed class TranscriptProjectionReader : IAsyncDisposable {
  internal const int WindowBlocks = 24;
  private const int WindowBytes = 128 * 1024;
  private readonly UrdStore store;
  private readonly TranscriptProjectionStorage storage;
  private readonly TranscriptMessageProjection messages;
  private readonly TranscriptFormatScheduler formats = new();
  private readonly Lock lifetime = new();
  private readonly CancellationTokenSource stopping = new();
  private readonly TaskCompletionSource readersDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
  private readonly Channel<TranscriptProjectionNotice> changes;
  private readonly Task warming;
  private int sweepCache;
  private int readers;
  private bool disposed;

  internal TranscriptProjectionReader(UrdStore store, TranscriptProjectionStorage storage, string cachePath,
      Action<Guid, bool, CancellationToken>? beforeFormatting) {
    this.store = store;
    this.storage = storage;
    messages = new(store.Content, cachePath, formats, beforeFormatting);
    changes = Channel.CreateBounded<TranscriptProjectionNotice>(
        new BoundedChannelOptions(64) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest },
        dropped => {
          if (dropped.Invalidate || dropped.Closed)
            Volatile.Write(ref sweepCache, 1);
        });
    store.TranscriptProjectionChanged += Observe;
    warming = Task.Run(WarmAsync, CancellationToken.None);
  }

  internal Task<TranscriptBlockWindow> ReadAsync(Guid sessionId, long revision,
      TranscriptSourceAnchor? anchor = null, CancellationToken cancellation = default) =>
      ReadAsync(sessionId, revision, anchor, timing: null, cancellation);

  internal Task<TranscriptBlockWindow> ReadAsync(Guid sessionId, long revision,
      TranscriptSourceAnchor? anchor, TranscriptReadTiming? timing, CancellationToken cancellation) =>
      ReadWindowAsync(sessionId, revision, anchor, null, null, timing, WindowBlocks, cancellation);

  internal Task<TranscriptBlockWindow> ReadAsync(Guid sessionId, long revision,
      TranscriptProjectionTarget target, TranscriptFoldOptions folds, TranscriptReadTiming? timing,
      int maximumBlocks, CancellationToken cancellation) {
    ArgumentNullException.ThrowIfNull(target);
    ArgumentNullException.ThrowIfNull(folds);
    ArgumentNullException.ThrowIfNull(folds.OpenExecutions);
    if (folds.OpenExecutions.Count > TranscriptFoldOptions.MaximumOpenExecutions || folds.OpenExecutions.Contains(Guid.Empty))
      throw new ArgumentException("Open executions must be bounded and nonempty identities.", nameof(folds));
    if (!Enum.IsDefined(target.Kind) || !double.IsFinite(target.Fraction) || target.Fraction is < 0 or > 1
        || (target.Kind is TranscriptProjectionTargetKind.Anchor or TranscriptProjectionTargetKind.Neighbor) != (target.Anchor is not null)
        || (target.Kind == TranscriptProjectionTargetKind.Neighbor ? target.Direction is not (-1 or 1) : target.Direction != 0))
      throw new ArgumentException("The projected target is invalid.", nameof(target));
    return ReadWindowAsync(sessionId, revision, target.Anchor, target,
        new TranscriptFoldOptions(folds.OpenExecutions.ToHashSet()), timing, maximumBlocks, cancellation);
  }

  private async Task<TranscriptBlockWindow> ReadWindowAsync(Guid sessionId, long revision,
      TranscriptSourceAnchor? anchor, TranscriptProjectionTarget? target, TranscriptFoldOptions? folds,
      TranscriptReadTiming? timing, int maximumBlocks, CancellationToken cancellation) {
    if (sessionId == Guid.Empty)
      throw new ArgumentException("A transcript window requires a session identity.", nameof(sessionId));
    ArgumentOutOfRangeException.ThrowIfNegative(revision);
    if (maximumBlocks is < 1 or > WindowBlocks)
      throw new ArgumentOutOfRangeException(nameof(maximumBlocks));
    if (anchor is { } requested && (requested.Entry.HistoryRevision != revision || requested.Utf8Offset < 0
        || requested.Entry.ExecutionId == Guid.Empty || requested.Entry.EntryId == Guid.Empty || !Enum.IsDefined(requested.Entry.Kind)))
      throw new ArgumentException("The source anchor must identify an entry in the requested revision.", nameof(anchor));

    lock (lifetime) {
      ObjectDisposedException.ThrowIf(disposed, this);
      readers++;
    }
    try {
      using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, stopping.Token);
      return await BuildWindowAsync(sessionId, revision, anchor, target, folds, timing, maximumBlocks, linked.Token);
    } finally {
      lock (lifetime) {
        if (--readers == 0 && disposed)
          readersDrained.TrySetResult();
      }
    }
  }

  // Read authoritative facts and cached pages on the request path. Only cache misses
  // admit formatter work; no viewport can hold a reader-wide permit while it waits.
  private async Task<TranscriptBlockWindow> BuildWindowAsync(Guid sessionId, long revision,
      TranscriptSourceAnchor? anchor, TranscriptProjectionTarget? projectionTarget, TranscriptFoldOptions? folds,
      TranscriptReadTiming? timing, int maximumBlocks, CancellationToken cancellation) {
    cancellation.ThrowIfCancellationRequested();
    long started = timing is null ? 0 : Stopwatch.GetTimestamp();
    int neighbors = maximumBlocks;
    var plan = projectionTarget is null ? storage.Read(sessionId, revision, anchor?.Entry, neighbors)
        : storage.ReadProjected(sessionId, revision, projectionTarget, folds!, neighbors);
    if (plan.Projection is not null)
      anchor = projectionTarget!.Kind == TranscriptProjectionTargetKind.Tail ? null : plan.Projection.Anchor;
    if (timing is not null) timing.StorageMs += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    started = timing is null ? 0 : Stopwatch.GetTimestamp();
    var window = new TranscriptWindowBuilder(maximumBlocks, WindowBytes);
    if (plan.Entries.Count != 0) {
      using var viewport = formats.PrioritizeViewport();
      TranscriptProjectionEntry target = plan.Entries[plan.Target];
      // Position weight includes a fixed row allowance in addition to the committed UTF-8 bytes.
      const int entryAllowance = 256;
      if (anchor is { } requested && requested.Utf8Offset > (target.Entry.Text is null ? 0 : target.Weight - entryAllowance))
        throw new ArgumentOutOfRangeException(nameof(anchor), "The anchor lies outside the committed source extent.");
      var selected = await ReadEntryAsync(sessionId, target, anchor, timing, cancellation);
      bool backwards = projectionTarget is { Kind: TranscriptProjectionTargetKind.Neighbor, Direction: < 0 };
      window.AddTarget(selected, fromTail: anchor is null || backwards);
      if (backwards) {
        for (int index = plan.Target - 1; !window.IsFull && !window.HasBefore && index >= 0; index--)
          window.AddPrevious(await ReadEntryAsync(sessionId, plan.Entries[index], null, timing, cancellation));
      }
      for (int index = plan.Target + 1; !window.IsFull && !window.HasAfter && index < plan.Entries.Count; index++)
        window.AddNext(await ReadEntryAsync(sessionId, plan.Entries[index], null, timing, cancellation, fromStart: true));
      for (int index = plan.Target - 1; !backwards && !window.IsFull && !window.HasBefore && index >= 0; index--)
        window.AddPrevious(await ReadEntryAsync(sessionId, plan.Entries[index], null, timing, cancellation));
    }

    if (timing is not null) timing.EntryMs += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    started = timing is null ? 0 : Stopwatch.GetTimestamp();
    cancellation.ThrowIfCancellationRequested();
    long[] ordinals = window.Rows.Select(item => item.Ordinal).ToArray();
    var images = storage.ReadManagedImages(window.ImageKeys());
    if (!storage.StillCurrent(plan.State, ordinals, plan.Projection?.WorkVersion))
      throw new InvalidOperationException("The projected transcript window was retracted. Read it again.");
    var result = window.Finish(plan, images);
    if (timing is not null) timing.StorageMs += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    return result;
  }

  private async Task<TranscriptProjectedEntry> ReadEntryAsync(Guid sessionId, TranscriptProjectionEntry row,
      TranscriptSourceAnchor? anchor, TranscriptReadTiming? timing, CancellationToken cancellation, bool fromStart = false) {
    cancellation.ThrowIfCancellationRequested();
    if (row.Collapsed || row.Entry.Text is null)
      return new(row, new([], false, false));
    if (fromStart)
      anchor = new(row.Entry.Entry, -1); // Before even zero-width records at the start.
    if (timing is null)
      return new(row, await messages.ReadAsync(sessionId, row, anchor, WindowBlocks, cancellation));
    timing.EntryCount++;
    long started = Stopwatch.GetTimestamp();
    Task<TranscriptMessagePage> pending = messages.ReadAsync(sessionId, row, anchor, WindowBlocks, cancellation);
    timing.CacheMs += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    started = Stopwatch.GetTimestamp();
    TranscriptMessagePage page = await pending;
    timing.FormatterMs += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    return new(row, page);
  }

  // Commit observers enqueue only bounded keys and never wait for formatting, SQLite or compression.
  private void Observe(TranscriptProjectionNotice notice) => changes.Writer.TryWrite(notice);

  private async Task WarmAsync() {
    CancellationToken cancellation = stopping.Token;
    var versions = new Dictionary<Guid, TranscriptWarmState>();
    try {
      while (await changes.Reader.WaitToReadAsync(cancellation)) {
        var pending = new Dictionary<Guid, TranscriptProjectionNotice>();
        for (int count = 0; count < 64 && changes.Reader.TryRead(out var notice); count++) {
          bool invalidate = notice.Invalidate || pending.GetValueOrDefault(notice.SessionId).Invalidate;
          pending[notice.SessionId] = notice with { Invalidate = invalidate };
        }
        if (Interlocked.Exchange(ref sweepCache, 0) != 0) {
          messages.RetractAll();
          versions.Clear();
        }
        foreach (var notice in pending.Values) {
          cancellation.ThrowIfCancellationRequested();
          await WarmAsync(notice, versions, cancellation);
        }
      }
    } catch (OperationCanceledException) when (cancellation.IsCancellationRequested) {
      // Shutdown drains the active work and drops the remaining derived hints.
    }
  }

  private async Task WarmAsync(TranscriptProjectionNotice notice, Dictionary<Guid, TranscriptWarmState> versions,
      CancellationToken cancellation) {
    if (notice.Invalidate || notice.Closed) {
      messages.RetractSession(notice.SessionId);
      versions.Remove(notice.SessionId);
    }
    if (notice.Closed)
      return;

    try {
      long? version = storage.ReadVersion(notice.SessionId, notice.Revision);
      TranscriptWarmState? prior = versions.GetValueOrDefault(notice.SessionId);
      if (version is null || (prior is { OpenEntry: null } && prior.Version == version))
        return;

      var plan = storage.Read(notice.SessionId, notice.Revision, null, neighbors: 2);
      // A batch of tool calls can move the formerly open entry out of the recent range.
      if (prior?.OpenEntry is { } open && open.HistoryRevision == notice.Revision
          && !plan.Entries.Any(row => row.Entry.Entry == open)) {
        var previous = storage.Read(notice.SessionId, notice.Revision, open, neighbors: 0);
        await messages.ReadAsync(notice.SessionId, previous.Entries[previous.Target], null, WindowBlocks,
            cancellation, background: true);
      }
      var current = new Dictionary<TranscriptEntryRef, TranscriptTextFacts>();
      foreach (var row in plan.Entries) {
        if (row.Entry.Text is not { } text)
          continue;
        current.Add(row.Entry.Entry, text);
        if (prior?.Entries.GetValueOrDefault(row.Entry.Entry) != text)
          await messages.ReadAsync(notice.SessionId, row, null, WindowBlocks, cancellation, background: true);
      }
      if (versions.Count >= 64)
        versions.Clear();
      versions[notice.SessionId] = new(plan.State.PositionVersion, current,
          current.LastOrDefault(entry => !entry.Value.IsClosed).Key);
    } catch (Exception error) when (error is KeyNotFoundException or HistoryRevisionConflictException
        or InvalidOperationException or SqliteException or InvalidDataException) {
      // A failed hint is not a read failure. The next request captures and validates durable facts again.
    }
  }

  public async ValueTask DisposeAsync() {
    lock (lifetime) {
      if (disposed)
        return;
      disposed = true;
      if (readers == 0)
        readersDrained.TrySetResult();
    }
    store.TranscriptProjectionChanged -= Observe;
    changes.Writer.TryComplete();
    await stopping.CancelAsync();
    try {
      await warming;
    } finally {
      await readersDrained.Task;
      await formats.DisposeAsync();
      try {
        messages.Dispose();
      } finally {
        stopping.Dispose();
        store.ReleaseTranscriptProjection();
      }
    }
  }
}
