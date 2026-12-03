using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using Urd.Core.Sessions;
using Urd.Core.Storage;

namespace Urd.Core.TranscriptProjection;

// The preview publisher opts in; legacy transcript reads and execution do not use this projection.
internal sealed class TranscriptProjectionReader : IAsyncDisposable {
  internal const int WindowBlocks = 24;
  internal const int DenseWindowBlocks = 48;
  private const int WindowBytes = 128 * 1024;
  private readonly UrdStore store;
  private readonly TranscriptProjectionStorage storage;
  private readonly TranscriptMessageProjection messages;
  private readonly TranscriptExactProjection exact;
  private readonly Lazy<TranscriptSimplifiedMessages> simplified;
  private readonly TranscriptFormatScheduler formats = new();
  private readonly Lock lifetime = new();
  private readonly CancellationTokenSource stopping = new();
  private readonly TaskCompletionSource readersDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
  private readonly Channel<TranscriptProjectionNotice> changes;
  private readonly Task warming;
  private int sweepCache;
  private int warmLegacy;
  private int readers;
  private bool disposed;

  internal TranscriptProjectionReader(UrdStore store, TranscriptProjectionStorage storage, string cachePath,
      Action<Guid, bool, CancellationToken>? beforeFormatting, ITranscriptExactRebuild? exactRebuild, bool warmLegacy) {
    this.store = store;
    this.storage = storage;
    this.warmLegacy = warmLegacy ? 1 : 0;
    simplified = new(() => {
      var reader = new TranscriptSimplifiedMessages(store.Content, cachePath + ".simple", beforeFormatting);
      reader.ReadChanged += completion => SimplifiedReadChanged?.Invoke(completion);
      return reader;
    });
    exact = new(store.Content, cachePath + ".exact", exactRebuild);
    messages = new(store.Content, cachePath, formats, exact, beforeFormatting);
    changes = Channel.CreateBounded<TranscriptProjectionNotice>(
        new BoundedChannelOptions(64) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest },
        dropped => {
          if (dropped.Invalidate || dropped.Closed)
            Volatile.Write(ref sweepCache, 1);
        });
    store.TranscriptProjectionChanged += Observe;
    warming = Task.Run(WarmAsync, CancellationToken.None);
  }

  internal event Action<TranscriptExactCompletion> ExactCompleted {
    add => exact.Queue.Completed += value;
    remove => exact.Queue.Completed -= value;
  }

  internal event Action<TranscriptExactCompletion> ExactReadChanged {
    add => exact.Queue.ReadChanged += value;
    remove => exact.Queue.ReadChanged -= value;
  }

  internal long ExactReadVersion => exact.Queue.Version;

  internal event Action<TranscriptExactCompletion>? SimplifiedReadChanged;

  internal long SimplifiedReadVersion => simplified.IsValueCreated ? simplified.Value.ReadVersion : 0;

  internal void EnableLegacyWarming() => Volatile.Write(ref warmLegacy, 1);

  internal Task<TranscriptWindowResult> ReadSimplifiedWindowAsync(Guid sessionId, long revision,
      TranscriptProjectionTarget target, TranscriptFoldOptions folds, TranscriptReadTiming? timing,
      int maximumBlocks, CancellationToken cancellation, bool retry = false) =>
      ReadProjectedAsync(sessionId, revision, target, folds, timing, maximumBlocks, retry, simplified: true, cancellation);

  // Existing shadow/checkpoint callers require immediate coverage and do not
  // manage deferrals. They must never wait for or synthesize exact output.
  internal async Task<TranscriptBlockWindow> ReadAsync(Guid sessionId, long revision,
      TranscriptSourceAnchor? anchor = null, CancellationToken cancellation = default) =>
      RequireWindow(await ReadWindowAsync(sessionId, revision, anchor, cancellation: cancellation));

  internal async Task<TranscriptBlockWindow> ReadAsync(Guid sessionId, long revision,
      TranscriptProjectionTarget target, TranscriptFoldOptions folds, TranscriptReadTiming? timing,
      int maximumBlocks, CancellationToken cancellation) =>
      RequireWindow(await ReadWindowAsync(sessionId, revision, target, folds, timing, maximumBlocks, cancellation));

  private static TranscriptBlockWindow RequireWindow(TranscriptWindowResult result) => result is TranscriptWindowResult.Ready ready
      ? ready.Window : throw new InvalidOperationException("The projected transcript is not ready. Read the typed window outcome.");

  internal Task<TranscriptWindowResult> ReadWindowAsync(Guid sessionId, long revision,
      TranscriptSourceAnchor? anchor = null, bool retryExact = false, CancellationToken cancellation = default) =>
      ReadWindowAsync(sessionId, revision, anchor, null, null, null, WindowBlocks, retryExact, simplified: false, cancellation);

  internal Task<TranscriptWindowResult> ReadWindowAsync(Guid sessionId, long revision,
      TranscriptProjectionTarget target, TranscriptFoldOptions folds, TranscriptReadTiming? timing,
      int maximumBlocks, CancellationToken cancellation, bool retryExact = false) =>
      ReadProjectedAsync(sessionId, revision, target, folds, timing, maximumBlocks, retryExact, simplified: false, cancellation);

  private Task<TranscriptWindowResult> ReadProjectedAsync(Guid sessionId, long revision,
      TranscriptProjectionTarget target, TranscriptFoldOptions folds, TranscriptReadTiming? timing,
      int maximumBlocks, bool retry, bool simplified, CancellationToken cancellation) {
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
        new TranscriptFoldOptions(folds.OpenExecutions.ToHashSet()), timing, maximumBlocks, retry, simplified, cancellation);
  }

  private async Task<TranscriptWindowResult> ReadWindowAsync(Guid sessionId, long revision,
      TranscriptSourceAnchor? anchor, TranscriptProjectionTarget? target, TranscriptFoldOptions? folds,
      TranscriptReadTiming? timing, int maximumBlocks, bool retryExact, bool simplified, CancellationToken cancellation) {
    if (sessionId == Guid.Empty)
      throw new ArgumentException("A transcript window requires a session identity.", nameof(sessionId));
    ArgumentOutOfRangeException.ThrowIfNegative(revision);
    if (maximumBlocks < 1 || maximumBlocks > (simplified ? DenseWindowBlocks : WindowBlocks))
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
      using var admission = simplified ? await this.simplified.Value.AdmitAsync(linked.Token) : null;
      return await BuildWindowAsync(sessionId, revision, anchor, target, folds, timing, maximumBlocks, retryExact,
          simplified ? this.simplified.Value : null, linked.Token);
    } finally {
      lock (lifetime) {
        if (--readers == 0 && disposed)
          readersDrained.TrySetResult();
      }
    }
  }

  // Read authoritative facts and cached pages on the request path. Only cache misses
  // admit formatter work; no viewport can hold a reader-wide permit while it waits.
  private async Task<TranscriptWindowResult> BuildWindowAsync(Guid sessionId, long revision,
      TranscriptSourceAnchor? anchor, TranscriptProjectionTarget? projectionTarget, TranscriptFoldOptions? folds,
      TranscriptReadTiming? timing, int maximumBlocks, bool retryExact, TranscriptSimplifiedMessages? simple, CancellationToken cancellation) {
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
    Dictionary<long, (TranscriptExactKey Source, TranscriptSupportDisk? Disk)>? supportSources = null;
    List<TranscriptExactKey>? exactKeys = null;
    bool prefixPending = false;
    using var viewport = plan.Entries.Count == 0 || simple is not null ? null : formats.PrioritizeViewport();
    if (plan.Entries.Count != 0) {
      TranscriptProjectionEntry target = plan.Entries[plan.Target];
      // Position weight includes a fixed row allowance in addition to the committed UTF-8 bytes.
      const int entryAllowance = 256;
      if (anchor is { } requested && requested.Utf8Offset > (target.Entry.Text is null ? 0 : target.Weight - entryAllowance))
        throw new ArgumentOutOfRangeException(nameof(anchor), "The anchor lies outside the committed source extent.");
      bool backwards = projectionTarget is { Kind: TranscriptProjectionTargetKind.Neighbor, Direction: < 0 };
      var pending = await AddEntryAsync(target, anchor, entry => window.AddTarget(entry, fromTail: anchor is null || backwards));
      if (pending is not null)
        return pending;
      if (backwards && await AddPreviousAsync() is { } before)
        return before;
      for (int index = plan.Target + 1; !window.IsFull && !window.HasAfter && index < plan.Entries.Count; index++) {
        var row = plan.Entries[index];
        if (await AddEntryAsync(row, new(row.Entry.Entry, -1), window.AddNext) is { } after)
          return after;
      }
      if (!backwards && await AddPreviousAsync() is { } previous)
        return previous;
    }

    if (timing is not null) timing.EntryMs += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    started = timing is null ? 0 : Stopwatch.GetTimestamp();
    cancellation.ThrowIfCancellationRequested();
    long[] ordinals = window.Rows.Select(item => item.Ordinal).ToArray();
    var (support, supportFailure) = await ResolveSupportAsync(window, supportSources, cancellation);
    cancellation.ThrowIfCancellationRequested();
    var images = storage.ReadManagedImages(window.ImageKeys());
    var fence = storage.ReadWindowFence(plan.State, ordinals, plan.Projection?.WorkVersion, exactKeys);
    if (fence.StaleExact is { } stale)
      return new TranscriptWindowResult.Unavailable(stale, new(TranscriptProjectionErrorReason.Stale, true));
    if (!fence.Current)
      throw new InvalidOperationException("The projected transcript window was retracted. Read it again.");
    if (supportFailure is not null)
      return supportFailure;
    var result = window.Finish(plan, images, support);
    if (simple is not null)
      result = result with { FormatterVersion = TranscriptSimplifiedMessages.RepresentationVersion, ProjectionPending = prefixPending };
    if (timing is not null) timing.StorageMs += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    return new TranscriptWindowResult.Ready(result);

    async Task<TranscriptWindowResult?> AddPreviousAsync() {
      for (int index = plan.Target - 1; !window.IsFull && !window.HasBefore && index >= 0; index--) {
        if (await AddEntryAsync(plan.Entries[index], null, window.AddPrevious) is { } pending)
          return pending;
      }
      return null;
    }

    async Task<TranscriptWindowResult?> AddEntryAsync(TranscriptProjectionEntry row, TranscriptSourceAnchor? position,
        Action<TranscriptProjectedEntry> add) {
      var read = await ReadEntryAsync(sessionId, row, position, timing, retryExact, simple, cancellation);
      if (read.Pending is { } pending)
        return pending;
      if (read.ExactKey is { } key) {
        (exactKeys ??= []).Add(key);
        prefixPending |= key.AllowAppend;
      }
      var page = read.Page!;
      if (simple is null && row.Entry.Text is { } facts && page.Blocks.Any(piece => piece.Block.Values.Any(value => value.Key is not null))) {
        var source = read.ExactKey ?? new(sessionId, new(row.Entry.Entry.EntryId, facts.From.Message.MessageId, row.Ordinal), facts);
        (supportSources ??= new()).Add(row.Ordinal, (source, page.SupportDisk));
      }
      add(new(row, page));
      return null;
    }
  }

  private async Task<(IReadOnlyDictionary<string, byte[]>? Values, TranscriptWindowResult.Unavailable? Failure)> ResolveSupportAsync(
      TranscriptWindowBuilder window, Dictionary<long, (TranscriptExactKey Source, TranscriptSupportDisk? Disk)>? sources,
      CancellationToken cancellation) {
    if (sources is null) return (null, null);
    var closure = new TranscriptSupportClosure();
    var hosts = window.Layout.Where(host => host.Values.Any(value => value.Key is not null)).ToArray();
    foreach (var host in hosts) {
      try {
        closure.Require(host);
      } catch (TranscriptSupportException error) {
        return Unavailable(host.Identity.EntryOrder, error);
      }
    }
    foreach (var keys in closure.Requirements().GroupBy(key => key.Identity.EntryOrder)) {
      var source = sources[keys.Key];
      try {
        if (source.Disk is { } disk) {
          foreach (var key in keys) await disk.ProveAsync(closure, key, cancellation);
          continue;
        }
        var local = hosts.Where(host => host.Identity.EntryOrder == keys.Key && host.LocalSupport is not null)
            .SelectMany(host => host.LocalSupport!).ToLookup(part => part.Key, part => part.Value);
        var missing = new HashSet<TranscriptSupportKey>();
        foreach (var key in keys) {
          if (local[key].FirstOrDefault() is { } parts)
            closure.Prove(key, parts, cancellation);
          else
            missing.Add(key);
        }
        if (missing.Count != 0) await messages.ReplaySupportAsync(source.Source, missing, closure, cancellation);
        if (missing.Count != 0) throw TranscriptSupportException.Unavailable();
      } catch (TranscriptSupportException error) {
        return Unavailable(keys.Key, error);
      }
    }
    return (closure.Finish(), null);

    (IReadOnlyDictionary<string, byte[]>?, TranscriptWindowResult.Unavailable) Unavailable(long order,
        TranscriptSupportException error) {
      var source = sources[order];
      if (error.Error.Reason == TranscriptProjectionErrorReason.SupportUnavailable && !error.CacheBusy)
        source.Disk?.Forget();
      return (null, new(source.Source, error.Error));
    }
  }

  private async Task<TranscriptMessageRead> ReadEntryAsync(Guid sessionId, TranscriptProjectionEntry row,
      TranscriptSourceAnchor? anchor, TranscriptReadTiming? timing, bool retryExact, TranscriptSimplifiedMessages? simple,
      CancellationToken cancellation) {
    cancellation.ThrowIfCancellationRequested();
    if (row.Collapsed || row.Entry.Text is null)
      return new(new([], false, false));
    if (timing is null)
      return await ReadAsync();
    timing.EntryCount++;
    long started = Stopwatch.GetTimestamp();
    var pending = ReadAsync();
    timing.CacheMs += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    started = Stopwatch.GetTimestamp();
    var result = await pending;
    timing.FormatterMs += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    return result;

    Task<TranscriptMessageRead> ReadAsync() => simple is null
        ? messages.ReadAsync(sessionId, row, anchor, WindowBlocks, cancellation, retryExact: retryExact)
        : simple.ReadAsync(sessionId, row, anchor, WindowBlocks, retryExact, cancellation);
  }

  // Commit observers enqueue only bounded keys and never wait for formatting, SQLite or compression.
  private void Observe(TranscriptProjectionNotice notice) {
    if (notice.Invalidate || notice.Closed) {
      exact.Queue.Retract(notice.SessionId);
      if (simplified.IsValueCreated)
        simplified.Value.Retract(notice.SessionId);
    }
    if (Volatile.Read(ref warmLegacy) != 0)
      changes.Writer.TryWrite(notice);
  }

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
      try {
        await formats.DisposeAsync();
      } finally {
        try {
          await exact.DisposeAsync();
          if (simplified.IsValueCreated)
            await simplified.Value.DisposeAsync();
        } finally {
          try {
            messages.Dispose();
          } finally {
            stopping.Dispose();
            store.ReleaseTranscriptProjection();
          }
        }
      }
    }
  }
}
