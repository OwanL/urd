using Urd.Core.Sessions;
using Urd.Core.Storage;

namespace Urd.Core.TranscriptProjection;

// The transcript watch uses this projection; raw history reads do not.
internal sealed class TranscriptProjectionReader : IAsyncDisposable {
  internal const int FormatterVersion = 10;
  internal const int WindowBlocks = 24;
  internal const int DenseWindowBlocks = 48;
  internal const int MaximumWindowBlocks = 192;
  private const int WindowBytes = 128 * 1024;
  private readonly UrdStore store;
  private readonly TranscriptProjectionStorage storage;
  private readonly TranscriptMessages messages;
  private readonly Lock lifetime = new();
  private readonly CancellationTokenSource stopping = new();
  private readonly TaskCompletionSource readersDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
  private int readers;
  private bool disposed;

  // Older builds wrote private render data next to the profile. Retire only
  // the known disposable format, under the same ownership lock they use.
  private static void RetireDiskCache(string databasePath) {
    string path = databasePath + ".transcript-cache.sqlite.simple";
    if (!File.Exists(path + ".lock")) return;
    try {
      using var owner = new FileStream(path + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None);
      foreach (string suffix in new[] { "", "-journal", "-wal", "-shm" })
        File.Delete(path + ".v10" + suffix);
    } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
      // An unavailable cache must never block the durable profile.
    }
  }

  private TranscriptProjectionReader(UrdStore store, TranscriptProjectionStorage storage,
      Action<Guid, bool, CancellationToken>? beforeFormatting) {
    this.store = store;
    this.storage = storage;
    RetireDiskCache(store.DatabasePath);
    messages = new(store.Content, beforeFormatting);
    store.HistoryRetracted += messages.Retract;
  }

  // The host drains the reader before disposing its source store.
  internal static TranscriptProjectionReader Open(UrdStore store, Action<Guid, bool, CancellationToken>? beforeFormatting = null) {
    var sources = store.TranscriptSources;
    sources.AcquireReader();
    try {
      return new(store, sources, beforeFormatting);
    } catch {
      sources.ReleaseReader();
      throw;
    }
  }

  internal event Action<TranscriptProjectionCompletion> ReadChanged {
    add => messages.ReadChanged += value;
    remove => messages.ReadChanged -= value;
  }

  internal long ReadVersion => messages.ReadVersion;

  internal async Task<TranscriptWindowResult> ReadWindowAsync(Guid sessionId, long revision,
      TranscriptProjectionTarget target, TranscriptFoldOptions folds, int maximumBlocks, CancellationToken cancellation,
      bool retry = false, int beforeBlocks = 0) {
    ArgumentNullException.ThrowIfNull(target);
    ArgumentNullException.ThrowIfNull(folds);
    ArgumentNullException.ThrowIfNull(folds.OpenExecutions);
    if (folds.OpenExecutions.Count > TranscriptFoldOptions.MaximumOpenExecutions || folds.OpenExecutions.Contains(Guid.Empty))
      throw new ArgumentException("Open executions must be bounded and nonempty identities.", nameof(folds));
    if (!Enum.IsDefined(target.Kind) || !double.IsFinite(target.Fraction) || target.Fraction is < 0 or > 1
        || (target.Kind is TranscriptProjectionTargetKind.Anchor or TranscriptProjectionTargetKind.Neighbor) != (target.Anchor is not null)
        || (target.Kind == TranscriptProjectionTargetKind.Neighbor ? target.Direction is not (-1 or 1) : target.Direction != 0))
      throw new ArgumentException("The projected target is invalid.", nameof(target));
    if (sessionId == Guid.Empty)
      throw new ArgumentException("A transcript window requires a session identity.", nameof(sessionId));
    ArgumentOutOfRangeException.ThrowIfNegative(revision);
    if (maximumBlocks < 1 || maximumBlocks > MaximumWindowBlocks)
      throw new ArgumentOutOfRangeException(nameof(maximumBlocks));
    if (beforeBlocks < 0 || beforeBlocks >= maximumBlocks)
      throw new ArgumentOutOfRangeException(nameof(beforeBlocks));
    if (target.Anchor is { } anchor && (anchor.Entry.HistoryRevision != revision || anchor.Utf8Offset < 0
        || anchor.Entry.ExecutionId == Guid.Empty || anchor.Entry.EntryId == Guid.Empty || !Enum.IsDefined(anchor.Entry.Kind)))
      throw new ArgumentException("The source anchor must identify an entry in the requested revision.", nameof(target));

    lock (lifetime) {
      ObjectDisposedException.ThrowIf(disposed, this);
      readers++;
    }
    try {
      using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, stopping.Token);
      using var admission = await messages.AdmitAsync(linked.Token);
      return await BuildWindowAsync(sessionId, revision, target, new(folds.OpenExecutions.ToHashSet()),
          maximumBlocks, retry, beforeBlocks, linked.Token);
    } finally {
      lock (lifetime) {
        if (--readers == 0 && disposed)
          readersDrained.TrySetResult();
      }
    }
  }

  private async Task<TranscriptWindowResult> BuildWindowAsync(Guid sessionId, long revision,
      TranscriptProjectionTarget target, TranscriptFoldOptions folds, int maximumBlocks, bool retry,
      int beforeBlocks, CancellationToken cancellation) {
    cancellation.ThrowIfCancellationRequested();
    var plan = storage.ReadProjected(sessionId, revision, target, folds, maximumBlocks);
    var anchor = target.Kind == TranscriptProjectionTargetKind.Tail ? null : plan.SourceAnchor;
    var window = new TranscriptWindowBuilder(maximumBlocks, WindowBytes);
    var sources = new List<TranscriptProjectionKey>();
    if (plan.Entries.Count != 0) {
      bool backwards = target is { Kind: TranscriptProjectionTargetKind.Neighbor, Direction: < 0 };
      bool reserveBefore = beforeBlocks > 0 && anchor is not null && !backwards;
      int targetBlocks = 0;
      var pending = await AddEntryAsync(plan.Entries[plan.Target], anchor, entry => {
        int split = 0;
        if (reserveBefore && entry.Page.Blocks.Count > 0) {
          int offset = anchor!.Before && anchor.Utf8Offset > 0 ? anchor.Utf8Offset - 1 : anchor.Utf8Offset;
          for (int index = 0; index < entry.Page.Blocks.Count; index++) {
            if (entry.Page.Blocks[index].Block.Source.Start <= offset)
              split = index;
          }
        }
        reserveBefore &= split > 0 || (!entry.Page.HasBefore && plan.Target > 0);
        if (reserveBefore) {
          bool markerBeforeText = split == 0 && !entry.Page.HasBefore && entry.Page.Blocks.Count > 0
              && entry.Row.Fold?.FirstOrder == entry.Row.Ordinal;
          window.MaximumBlocks = Math.Min(maximumBlocks, Math.Max(markerBeforeText ? 2 : 1, maximumBlocks - beforeBlocks));
          int firstBytes = entry.Page.Blocks.Count > split ? entry.Page.Blocks[split].Bytes : 0;
          window.MaximumMarkdownBytes = Math.Max(firstBytes, WindowBytes * window.MaximumBlocks / maximumBlocks);
        }
        var targetPage = split == 0 ? entry.Page : new TranscriptMessagePage(
            entry.Page.Blocks.Skip(split).ToArray(), true, entry.Page.HasAfter);
        window.AddTarget(entry with { Page = targetPage }, fromTail: anchor is null || backwards,
            preferMarker: anchor is { Before: true, Utf8Offset: 0 });
        targetBlocks = window.BlockCount;
        window.MaximumMarkdownBytes = WindowBytes;
        if (split > 0) {
          window.MaximumBlocks = Math.Min(maximumBlocks, targetBlocks + beforeBlocks);
          var prefix = new TranscriptMessagePage(entry.Page.Blocks.Take(split).ToArray(), entry.Page.HasBefore, true);
          window.AddPrevious(entry with { Page = prefix });
        }
      }, reserveBefore ? beforeBlocks : 0);
      if (pending is not null)
        return pending;
      if (reserveBefore) {
        window.MaximumBlocks = Math.Min(maximumBlocks, targetBlocks + beforeBlocks);
        if (!window.HasBefore && await AddPreviousAsync() is { } reserved)
          return reserved;
        window.MaximumBlocks = maximumBlocks;
      }
      if (backwards && await AddPreviousAsync() is { } before)
        return before;
      for (int index = plan.Target + 1; !window.IsFull && !window.HasAfter && index < plan.Entries.Count; index++) {
        var row = plan.Entries[index];
        if (await AddEntryAsync(row, new(row.Entry.Entry, -1), window.AddNext) is { } after)
          return after;
      }
      if (!backwards && !reserveBefore && await AddPreviousAsync() is { } previous)
        return previous;
    }

    cancellation.ThrowIfCancellationRequested();
    var images = storage.ReadManagedImages(window.ImageKeys());
    var fence = storage.ReadWindowFence(plan.State, plan.Projection.WorkVersion, sources);
    if (fence.SourceChanged)
      return new TranscriptWindowResult.Unavailable(new(TranscriptProjectionErrorReason.Stale, true));
    if (!fence.Current)
      throw new InvalidOperationException("The transcript window was retracted. Read it again.");
    return new TranscriptWindowResult.Ready(window.Finish(plan, images, sources.Any(source => source.AllowAppend),
        tail: target.Kind == TranscriptProjectionTargetKind.Tail));

    async Task<TranscriptWindowResult?> AddPreviousAsync() {
      for (int index = plan.Target - 1; !window.IsFull && !window.HasBefore && index >= 0; index--) {
        if (await AddEntryAsync(plan.Entries[index], null, window.AddPrevious) is { } pending)
          return pending;
      }
      return null;
    }

    async Task<TranscriptWindowResult?> AddEntryAsync(TranscriptProjectionEntry row, TranscriptSourceAnchor? position,
        Action<TranscriptWindowEntry> add, int before = 0) {
      cancellation.ThrowIfCancellationRequested();
      var read = row.Collapsed || row.Entry.Text is null ? new TranscriptMessageRead(new([], false, false))
          : await messages.ReadAsync(sessionId, row, position, maximumBlocks, retry, cancellation, before);
      if (read.Pending is { } pending)
        return pending;
      if (read.Source is { } source)
        sources.Add(source);
      add(new(row, read.Page!));
      return null;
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
    store.HistoryRetracted -= messages.Retract;
    await stopping.CancelAsync();
    try {
      await readersDrained.Task;
      await messages.DisposeAsync();
    } finally {
      stopping.Dispose();
      storage.ReleaseReader();
    }
  }
}
