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
  private readonly SemaphoreSlim viewport = new(1);
  private readonly CancellationTokenSource stopping = new();
  private readonly Channel<TranscriptProjectionNotice> changes;
  private readonly Task warming;
  private int sweepCache;
  private int disposed;

  internal TranscriptProjectionReader(UrdStore store, TranscriptProjectionStorage storage, string cachePath) {
    this.store = store;
    this.storage = storage;
    messages = new(store.Content, cachePath);
    changes = Channel.CreateBounded<TranscriptProjectionNotice>(
        new BoundedChannelOptions(64) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest },
        dropped => {
          if (dropped.Invalidate || dropped.Closed)
            Volatile.Write(ref sweepCache, 1);
        });
    store.TranscriptProjectionChanged += Observe;
    warming = Task.Run(WarmAsync, CancellationToken.None);
  }

  internal async Task<TranscriptBlockWindow> ReadAsync(Guid sessionId, long revision,
      TranscriptSourceAnchor? anchor = null, CancellationToken cancellation = default) {
    ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
    if (sessionId == Guid.Empty)
      throw new ArgumentException("A transcript window requires a session identity.", nameof(sessionId));
    ArgumentOutOfRangeException.ThrowIfNegative(revision);
    if (anchor is { } target && (target.Entry.HistoryRevision != revision || target.Utf8Offset < 0
        || target.Entry.ExecutionId == Guid.Empty || target.Entry.EntryId == Guid.Empty || !Enum.IsDefined(target.Entry.Kind)))
      throw new ArgumentException("The source anchor must identify an entry in the requested revision.", nameof(anchor));

    await viewport.WaitAsync(cancellation);
    try {
      ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
      return await Task.Run(() => Read(sessionId, revision, anchor, cancellation), cancellation);
    } finally {
      viewport.Release();
    }
  }

  private TranscriptBlockWindow Read(Guid sessionId, long revision, TranscriptSourceAnchor? anchor,
      CancellationToken cancellation) {
    const int neighbors = WindowBlocks;
    var plan = storage.Read(sessionId, revision, anchor?.Entry, neighbors);
    var window = new TranscriptWindowBuilder(WindowBlocks, WindowBytes);
    if (plan.Entries.Count != 0) {
      TranscriptProjectionEntry target = plan.Entries[plan.Target];
      // Position weight includes a fixed row allowance in addition to the committed UTF-8 bytes.
      const int entryAllowance = 256;
      if (anchor is { } requested && requested.Utf8Offset > (target.Entry.Text is null ? 0 : target.Weight - entryAllowance))
        throw new ArgumentOutOfRangeException(nameof(anchor), "The anchor lies outside the committed source extent.");
      var selected = ReadEntry(sessionId, target, anchor, cancellation);
      window.AddTarget(selected, fromTail: anchor is null);
      for (int index = plan.Target + 1; !window.IsFull && !window.HasAfter && index < plan.Entries.Count; index++)
        window.AddNext(ReadEntry(sessionId, plan.Entries[index], null, cancellation, fromStart: true));
      for (int index = plan.Target - 1; !window.IsFull && !window.HasBefore && index >= 0; index--)
        window.AddPrevious(ReadEntry(sessionId, plan.Entries[index], null, cancellation));
    }

    long[] ordinals = window.Rows.Select(item => item.Ordinal).ToArray();
    var images = storage.ReadManagedImages(window.ImageKeys());
    if (!storage.StillCurrent(plan.State, ordinals))
      throw new InvalidOperationException("The projected transcript window was retracted. Read it again.");
    return window.Finish(plan, images);
  }

  private TranscriptProjectedEntry ReadEntry(Guid sessionId, TranscriptProjectionEntry row,
      TranscriptSourceAnchor? anchor, CancellationToken cancellation, bool fromStart = false) {
    cancellation.ThrowIfCancellationRequested();
    if (row.Entry.Text is null)
      return new(row, new([], false, false));
    if (fromStart)
      anchor = new(row.Entry.Entry, -1); // Before even zero-width records at the start.
    return new(row, messages.Read(sessionId, row, anchor, WindowBlocks, cancellation));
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
          Warm(notice, versions, cancellation);
        }
      }
    } catch (OperationCanceledException) when (cancellation.IsCancellationRequested) {
      // Shutdown drains the active work and drops the remaining derived hints.
    }
  }

  private void Warm(TranscriptProjectionNotice notice, Dictionary<Guid, TranscriptWarmState> versions,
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
        messages.Read(notice.SessionId, previous.Entries[previous.Target], null, 1, cancellation);
      }
      var current = new Dictionary<TranscriptEntryRef, TranscriptTextFacts>();
      foreach (var row in plan.Entries) {
        if (row.Entry.Text is not { } text)
          continue;
        current.Add(row.Entry.Entry, text);
        if (prior?.Entries.GetValueOrDefault(row.Entry.Entry) != text)
          messages.Read(notice.SessionId, row, null, 1, cancellation);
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
    if (Interlocked.Exchange(ref disposed, 1) != 0)
      return;
    store.TranscriptProjectionChanged -= Observe;
    changes.Writer.TryComplete();
    await stopping.CancelAsync();
    try {
      await warming;
    } finally {
      await viewport.WaitAsync(CancellationToken.None);
      try {
        messages.Dispose();
      } finally {
        stopping.Dispose();
        viewport.Release();
        store.ReleaseTranscriptProjection();
      }
    }
  }
}
