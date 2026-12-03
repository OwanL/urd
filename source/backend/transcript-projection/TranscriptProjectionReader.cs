using Urd.Core.Sessions;
using Urd.Core.Storage;

namespace Urd.Core.TranscriptProjection;

// The opt-in watch uses this projection; legacy transcript reads do not.
internal sealed class TranscriptProjectionReader : IAsyncDisposable {
  internal const int WindowBlocks = 24;
  internal const int DenseWindowBlocks = 48;
  private const int WindowBytes = 128 * 1024;
  private readonly UrdStore store;
  private readonly TranscriptProjectionStorage storage;
  private readonly TranscriptMessages messages;
  private readonly Lock lifetime = new();
  private readonly CancellationTokenSource stopping = new();
  private readonly TaskCompletionSource readersDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
  private int readers;
  private bool disposed;

  internal TranscriptProjectionReader(UrdStore store, TranscriptProjectionStorage storage, string cachePath,
      Action<Guid, bool, CancellationToken>? beforeFormatting) {
    this.store = store;
    this.storage = storage;
    messages = new(store.Content, cachePath, beforeFormatting);
    store.TranscriptProjectionChanged += Observe;
  }

  internal event Action<TranscriptProjectionCompletion> ReadChanged {
    add => messages.ReadChanged += value;
    remove => messages.ReadChanged -= value;
  }

  internal long ReadVersion => messages.ReadVersion;

  internal async Task<TranscriptWindowResult> ReadWindowAsync(Guid sessionId, long revision,
      TranscriptProjectionTarget target, TranscriptFoldOptions folds, int maximumBlocks, CancellationToken cancellation,
      bool retry = false) {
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
    if (maximumBlocks < 1 || maximumBlocks > DenseWindowBlocks)
      throw new ArgumentOutOfRangeException(nameof(maximumBlocks));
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
          maximumBlocks, retry, linked.Token);
    } finally {
      lock (lifetime) {
        if (--readers == 0 && disposed)
          readersDrained.TrySetResult();
      }
    }
  }

  private async Task<TranscriptWindowResult> BuildWindowAsync(Guid sessionId, long revision,
      TranscriptProjectionTarget target, TranscriptFoldOptions folds, int maximumBlocks, bool retry,
      CancellationToken cancellation) {
    cancellation.ThrowIfCancellationRequested();
    var plan = storage.ReadProjected(sessionId, revision, target, folds, maximumBlocks);
    var anchor = target.Kind == TranscriptProjectionTargetKind.Tail ? null : plan.Projection.Anchor;
    var window = new TranscriptWindowBuilder(maximumBlocks, WindowBytes);
    var sources = new List<TranscriptProjectionKey>();
    if (plan.Entries.Count != 0) {
      bool backwards = target is { Kind: TranscriptProjectionTargetKind.Neighbor, Direction: < 0 };
      var pending = await AddEntryAsync(plan.Entries[plan.Target], anchor,
          entry => window.AddTarget(entry, fromTail: anchor is null || backwards));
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

    cancellation.ThrowIfCancellationRequested();
    var images = storage.ReadManagedImages(window.ImageKeys());
    var fence = storage.ReadWindowFence(plan.State, plan.Projection.WorkVersion, sources);
    if (fence.StaleSource is { } stale)
      return new TranscriptWindowResult.Unavailable(stale, new(TranscriptProjectionErrorReason.Stale, true));
    if (!fence.Current)
      throw new InvalidOperationException("The projected transcript window was retracted. Read it again.");
    return new TranscriptWindowResult.Ready(window.Finish(plan, images, sources.Any(source => source.AllowAppend)));

    async Task<TranscriptWindowResult?> AddPreviousAsync() {
      for (int index = plan.Target - 1; !window.IsFull && !window.HasBefore && index >= 0; index--) {
        if (await AddEntryAsync(plan.Entries[index], null, window.AddPrevious) is { } pending)
          return pending;
      }
      return null;
    }

    async Task<TranscriptWindowResult?> AddEntryAsync(TranscriptProjectionEntry row, TranscriptSourceAnchor? position,
        Action<TranscriptProjectedEntry> add) {
      cancellation.ThrowIfCancellationRequested();
      var read = row.Collapsed || row.Entry.Text is null ? new TranscriptMessageRead(new([], false, false))
          : await messages.ReadAsync(sessionId, row, position, WindowBlocks, retry, cancellation);
      if (read.Pending is { } pending)
        return pending;
      if (read.Source is { } source)
        sources.Add(source);
      add(new(row, read.Page!));
      return null;
    }
  }

  // Commit observers enqueue only bounded keys and never wait for formatting, SQLite or compression.
  private void Observe(TranscriptProjectionNotice notice) {
    if (notice.Invalidate || notice.Closed)
      messages.Retract(notice.SessionId);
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
    await stopping.CancelAsync();
    try {
      await readersDrained.Task;
      await messages.DisposeAsync();
    } finally {
      stopping.Dispose();
      store.ReleaseTranscriptProjection();
    }
  }
}
