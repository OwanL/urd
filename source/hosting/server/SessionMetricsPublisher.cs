using System.Text.Json;
using Urd.Core.Sessions;
using Urd.Core.Usage;

namespace Urd.Server;

internal sealed record SessionMetricsUpdate(SessionMetrics? Metrics, SessionCostMetrics? Usage,
    bool SnapshotFailed, bool UsageFailed);

internal sealed record SessionCostMetrics(UsageTotals Totals, bool TotalsComplete);

// One host reader shares results across pages. Registration batches run immediately; only live invalidations coalesce.
internal sealed class SessionMetricsPublisher(
    Func<IReadOnlyList<Guid>, IReadOnlyDictionary<Guid, StoredSessionMetrics>> readInitialMetrics,
    Func<IReadOnlyList<Guid>, IReadOnlyDictionary<Guid, UsageTotals>> readInitialUsage,
    Func<PrimarySession, CancellationToken, Task<SessionMetrics>> readMetrics,
    Func<Guid, UsageSummary> readUsage, Action<Guid, Exception> reportFailure, TimeProvider? clock = null) : IAsyncDisposable {
  private static readonly TimeSpan CoalesceInterval = TimeSpan.FromMilliseconds(75);
  private readonly TimeProvider time = clock ?? TimeProvider.System;
  private readonly object gate = new();
  private readonly CancellationTokenSource stopping = new();
  private readonly Dictionary<Guid, Entry> entries = new();
  private readonly LinkedList<List<Entry>> seeds = new();
  private readonly LinkedList<Entry> pending = new();
  private Task? worker;
  private TaskCompletionSource? wake;
  private bool disposed;

  internal (IDisposable Subscription, SessionMetricsUpdate? Replay)[] SubscribeBatch(
      IReadOnlyList<(PrimarySession Session, Action<SessionMetricsUpdate> Publish)> interests) {
    if (interests.Count > SessionEventQueue.MaxOpenSessions)
      throw new ArgumentOutOfRangeException(nameof(interests));

    lock (gate) {
      ObjectDisposedException.ThrowIf(disposed, this);
      var subscriptions = new (IDisposable, SessionMetricsUpdate?)[interests.Count];
      var seed = new List<Entry>();
      for (int index = 0; index < interests.Count; index++) {
        var (session, publish) = interests[index];
        if (!entries.TryGetValue(session.Id, out Entry? entry)) {
          entry = new Entry(session);
          entries.Add(session.Id, entry);
          seed.Add(entry);
        }
        entry.Listeners.Add(publish);
        subscriptions[index] = (new Subscription(this, entry, publish), entry.Latest);
        Invalidate(entry, FailedReads(entry.Latest));
      }
      if (seed.Count != 0) {
        LinkedListNode<List<Entry>> node = seeds.AddLast(seed);
        foreach (Entry entry in seed)
          entry.Seed = node;
        Schedule();
      }
      return subscriptions;
    }
  }

  internal void InvalidateSnapshot(Guid session, long version) {
    lock (gate) {
      if (entries.TryGetValue(session, out Entry? entry) && version > entry.SnapshotVersion) {
        entry.SnapshotVersion = version;
        Invalidate(entry, Reads.Snapshot);
      }
    }
  }

  internal void InvalidateUsage(Guid session) {
    lock (gate) {
      if (entries.TryGetValue(session, out Entry? entry))
        Invalidate(entry, Reads.Usage);
    }
  }

  private void Remove(Entry entry, Action<SessionMetricsUpdate> listener) {
    lock (gate) {
      if (!entry.Listeners.Remove(listener) || entry.Listeners.Count != 0)
        return;
      entries.Remove(entry.Session.Id);
      if (entry.Seed is { } seed) {
        seed.Value.Remove(entry);
        if (seed.Value.Count == 0)
          seeds.Remove(seed);
        entry.Seed = null;
      }
      if (entry.Node is { } node) {
        pending.Remove(node);
        entry.Node = null;
        wake?.TrySetResult();
      }
    }
  }

  private void Invalidate(Entry entry, Reads reads) {
    if (reads == Reads.None)
      return;
    entry.Dirty |= reads | FailedReads(entry.Latest);
    QueueRefresh(entry);
  }

  private void QueueRefresh(Entry entry) {
    // Do not allow a live read to overtake its seed; keep any in-flight invalidation dirty.
    if (entry.Latest is null || entry.Dirty == Reads.None || entry.Node is not null)
      return;
    entry.QueuedAt = time.GetTimestamp();
    entry.Node = pending.AddLast(entry);
    Schedule();
  }

  private void Schedule() {
    wake?.TrySetResult();
    worker ??= Task.Run(() => RunAsync(stopping.Token), CancellationToken.None);
  }

  private async Task RunAsync(CancellationToken cancellation) {
    try {
      while (true) {
        cancellation.ThrowIfCancellationRequested();
        List<Entry>? seed = null;
        Entry? refresh = null;
        Reads reads = Reads.None;
        Task? signal = null;
        TimeSpan delay = default;
        lock (gate) {
          wake = null;
          if (disposed) {
            worker = null;
            return;
          }
          if (seeds.First is { } next) {
            seed = next.Value;
            seeds.RemoveFirst();
            foreach (Entry entry in seed)
              entry.Seed = null;
          }
          if (seed is null && pending.First is { } first) {
            Entry entry = first.Value;
            delay = CoalesceInterval - time.GetElapsedTime(entry.QueuedAt);
            if (delay <= TimeSpan.Zero) {
              refresh = entry;
              reads = entry.Dirty;
              entry.Dirty = Reads.None;
              entry.Node = null;
              pending.RemoveFirst();
            } else {
              wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
              signal = wake.Task;
            }
          }
          if (seed is null && refresh is null && signal is null) {
            worker = null;
            return;
          }
        }
        if (seed is not null)
          await SeedAsync(seed, cancellation);
        else if (refresh is not null)
          await RefreshAsync(refresh, reads, cancellation);
        else {
          try {
            await signal!.WaitAsync(delay, time, cancellation);
          } catch (TimeoutException) {
            // The coalescing deadline expired; take the pending refresh on the next iteration.
          }
        }
      }
    } catch (OperationCanceledException) when (cancellation.IsCancellationRequested) {
      // Shutdown drains the worker before disposing the store.
    }
  }

  private async Task SeedAsync(List<Entry> seed, CancellationToken cancellation) {
    Guid[] ids = seed.Select(entry => entry.Session.Id).ToArray();
    var (metrics, snapshotFailure) = ReadBatch(readInitialMetrics, ids);
    cancellation.ThrowIfCancellationRequested();
    var (usage, usageFailure) = ReadBatch(readInitialUsage, ids);
    cancellation.ThrowIfCancellationRequested();
    // Apply live state under each session's gate without any more storage reads.
    await Task.WhenAll(seed.Select(entry => PublishSeedAsync(entry, metrics, snapshotFailure, usage, usageFailure, cancellation)));
  }

  private static (IReadOnlyDictionary<Guid, T>? Values, Exception? Failure) ReadBatch<T>(
      Func<IReadOnlyList<Guid>, IReadOnlyDictionary<Guid, T>> read, Guid[] ids) {
    try {
      return (read(ids), null);
    } catch (Exception failure) when (IsReadFailure(failure)) {
      return (null, failure);
    }
  }

  private async Task PublishSeedAsync(Entry entry, IReadOnlyDictionary<Guid, StoredSessionMetrics>? metrics,
      Exception? snapshotFailure, IReadOnlyDictionary<Guid, UsageTotals>? usage, Exception? usageFailure,
      CancellationToken cancellation) {
    lock (gate) {
      if (entry.Listeners.Count == 0)
        return;
    }
    Guid id = entry.Session.Id;
    SessionMetrics? snapshot = null;
    if (metrics?.TryGetValue(id, out StoredSessionMetrics? stored) == true) {
      try {
        snapshot = await entry.Session.ProjectMetricsAsync(stored, cancellation);
      } catch (KeyNotFoundException) {
        // The session closed after the batch read.
      }
    } else if (snapshotFailure is not null) {
      reportFailure(id, snapshotFailure);
    }
    SessionCostMetrics? cost = null;
    if (usage?.TryGetValue(id, out UsageTotals? totals) == true)
      cost = new(totals, true);
    else if (usageFailure is not null)
      reportFailure(id, usageFailure);

    Publish(entry, new(snapshot, cost, snapshot is null, cost is null));
  }

  private async Task RefreshAsync(Entry entry, Reads reads, CancellationToken cancellation) {
    SessionMetricsUpdate next = entry.Latest!;
    if ((reads & Reads.Snapshot) != 0) {
      try {
        next = next with { Metrics = await readMetrics(entry.Session, cancellation), SnapshotFailed = false };
      } catch (Exception failure) when (failure is KeyNotFoundException || IsReadFailure(failure)) {
        if (failure is not KeyNotFoundException && !next.SnapshotFailed)
          reportFailure(entry.Session.Id, failure);
        next = next with { SnapshotFailed = true };
      }
    }

    cancellation.ThrowIfCancellationRequested();
    lock (gate) {
      if (entry.Listeners.Count == 0)
        return;
    }
    if ((reads & Reads.Usage) != 0) {
      try {
        UsageSummary usage = readUsage(entry.Session.Id);
        next = next with { Usage = new(usage.Totals, usage.TotalsComplete), UsageFailed = false };
      } catch (Exception failure) when (IsReadFailure(failure)) {
        if (!next.UsageFailed)
          reportFailure(entry.Session.Id, failure);
        next = next with { UsageFailed = true };
      }
    }
    Publish(entry, next);
  }

  private void Publish(Entry entry, SessionMetricsUpdate update) {
    Action<SessionMetricsUpdate>[] listeners;
    lock (gate) {
      if (entry.Listeners.Count == 0 || update == entry.Latest)
        return;
      entry.Latest = update;
      QueueRefresh(entry);
      listeners = entry.Listeners.ToArray();
    }
    // Page callbacks take their registration gate, and may concurrently release their subscription.
    foreach (Action<SessionMetricsUpdate> listener in listeners)
      listener(update);
  }

  public async ValueTask DisposeAsync() {
    Task? draining;
    lock (gate) {
      if (disposed)
        return;
      disposed = true;
      foreach (Entry entry in entries.Values) {
        entry.Listeners.Clear();
        entry.Node = null;
        entry.Seed = null;
      }
      entries.Clear();
      seeds.Clear();
      pending.Clear();
      draining = worker;
    }
    await stopping.CancelAsync();
    if (draining is not null)
      await draining;
    stopping.Dispose();
  }

  private static bool IsReadFailure(Exception failure) => failure is JsonException || HttpRouteHelpers.IsStorageFailure(failure);

  private static Reads FailedReads(SessionMetricsUpdate? update) =>
      (update?.SnapshotFailed == true ? Reads.Snapshot : Reads.None)
      | (update?.UsageFailed == true ? Reads.Usage : Reads.None);

  [Flags]
  private enum Reads { None = 0, Snapshot = 1, Usage = 2 }

  private sealed class Entry(PrimarySession session) {
    internal PrimarySession Session { get; } = session;
    internal HashSet<Action<SessionMetricsUpdate>> Listeners { get; } = [];
    internal LinkedListNode<List<Entry>>? Seed { get; set; }
    internal LinkedListNode<Entry>? Node { get; set; }
    internal Reads Dirty { get; set; }
    internal long QueuedAt { get; set; }
    internal long SnapshotVersion { get; set; } = -1;
    internal SessionMetricsUpdate? Latest { get; set; }
  }

  private sealed class Subscription(SessionMetricsPublisher owner, Entry entry, Action<SessionMetricsUpdate> listener)
      : IDisposable {
    public void Dispose() => owner.Remove(entry, listener);
  }
}
