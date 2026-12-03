using Urd.Core.Sessions;
using Urd.Core.Usage;

namespace Urd.Server;

internal sealed record SessionMetricsUpdate(SessionMetrics? Metrics, SessionCostMetrics? Usage,
    bool SnapshotFailed, bool UsageFailed);

internal sealed record SessionCostMetrics(UsageTotals Totals, bool TotalsComplete);

// One reader for all pages. A session occupies at most one queue slot, with a trailing read for
// commits racing an in-flight read. No timer or retained values without interested pages.
internal sealed class SessionMetricsPublisher(
    Func<PrimarySession, CancellationToken, Task<SessionMetrics>> readMetrics,
    Func<Guid, UsageSummary> readUsage, Action<Guid, Exception> reportFailure) : IAsyncDisposable {
  private static readonly TimeSpan CoalesceInterval = TimeSpan.FromMilliseconds(75);
  private readonly object gate = new();
  private readonly CancellationTokenSource stopping = new();
  private readonly Dictionary<Guid, Entry> entries = new();
  private readonly LinkedList<Entry> pending = new();
  private Task? worker;
  private bool disposed;

  internal IDisposable Subscribe(PrimarySession session, Action<SessionMetricsUpdate> publish,
      out SessionMetricsUpdate? replay) {
    lock (gate) {
      ObjectDisposedException.ThrowIf(disposed, this);
      if (!entries.TryGetValue(session.Id, out Entry? entry)) {
        entry = new Entry(session);
        entries.Add(session.Id, entry);
        Enqueue(entry, Reads.All);
      }
      entry.Listeners.Add(publish);
      replay = entry.Latest;
      Reads failed = FailedReads(replay);
      if (failed != Reads.None)
        Enqueue(entry, failed);
      return new Subscription(this, entry, publish);
    }
  }

  internal void InvalidateSnapshot(Guid session, long version) {
    lock (gate) {
      if (entries.TryGetValue(session, out Entry? entry) && version > entry.SnapshotVersion) {
        entry.SnapshotVersion = version;
        Enqueue(entry, Reads.Snapshot);
      }
    }
  }

  internal void InvalidateUsage(Guid session) {
    lock (gate) {
      if (entries.TryGetValue(session, out Entry? entry))
        Enqueue(entry, Reads.Usage);
    }
  }

  private void Remove(Entry entry, Action<SessionMetricsUpdate> listener) {
    lock (gate) {
      if (!entry.Listeners.Remove(listener) || entry.Listeners.Count != 0)
        return;
      entries.Remove(entry.Session.Id);
      if (entry.Node is { } node) {
        pending.Remove(node);
        entry.Node = null;
      }
    }
  }

  private void Enqueue(Entry entry, Reads reads) {
    entry.Dirty |= reads | FailedReads(entry.Latest);
    entry.Node ??= pending.AddLast(entry);
    // Always enter RunAsync so shutdown cancellation is observed by the worker itself.
    worker ??= Task.Run(() => RunAsync(stopping.Token), CancellationToken.None);
  }

  private async Task RunAsync(CancellationToken cancellation) {
    try {
      while (true) {
        await Task.Delay(CoalesceInterval, cancellation);
        int count;
        lock (gate)
          count = pending.Count;
        for (int index = 0; index < count; index++) {
          var (entry, reads) = Take();
          if (entry is null)
            break;
          await RefreshAsync(entry, reads, cancellation);
        }
        lock (gate) {
          if (pending.Count == 0 || disposed) {
            worker = null;
            return;
          }
        }
      }
    } catch (OperationCanceledException) when (cancellation.IsCancellationRequested) {
      // Shutdown drains the worker before disposing the store.
    }
  }

  private (Entry? Entry, Reads Reads) Take() {
    lock (gate) {
      if (pending.First is not { } first)
        return default;
      Entry entry = first.Value;
      Reads reads = entry.Dirty;
      pending.RemoveFirst();
      entry.Node = null;
      entry.Dirty = Reads.None;
      return (entry, reads);
    }
  }

  private async Task RefreshAsync(Entry entry, Reads reads, CancellationToken cancellation) {
    SessionMetricsUpdate next = entry.Latest ?? new(null, null, false, false);
    if ((reads & Reads.Snapshot) != 0) {
      try {
        next = next with { Metrics = await readMetrics(entry.Session, cancellation), SnapshotFailed = false };
      } catch (Exception failure) when (failure is KeyNotFoundException || HttpRouteHelpers.IsStorageFailure(failure)) {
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
      } catch (Exception failure) when (HttpRouteHelpers.IsStorageFailure(failure)) {
        if (!next.UsageFailed)
          reportFailure(entry.Session.Id, failure);
        next = next with { UsageFailed = true };
      }
    }

    Action<SessionMetricsUpdate>[] listeners;
    lock (gate) {
      if (entry.Listeners.Count == 0 || next == entry.Latest)
        return;
      entry.Latest = next;
      listeners = entry.Listeners.ToArray();
    }
    // Page callbacks take their registration gate, and may concurrently release their subscription.
    foreach (Action<SessionMetricsUpdate> listener in listeners)
      listener(next);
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
      }
      entries.Clear();
      pending.Clear();
      draining = worker;
    }
    await stopping.CancelAsync();
    if (draining is not null)
      await draining;
    stopping.Dispose();
  }

  private static Reads FailedReads(SessionMetricsUpdate? update) =>
      (update?.SnapshotFailed == true ? Reads.Snapshot : Reads.None)
      | (update?.UsageFailed == true ? Reads.Usage : Reads.None);

  [Flags]
  private enum Reads { None = 0, Snapshot = 1, Usage = 2, All = Snapshot | Usage }

  private sealed class Entry(PrimarySession session) {
    internal PrimarySession Session { get; } = session;
    internal HashSet<Action<SessionMetricsUpdate>> Listeners { get; } = [];
    internal LinkedListNode<Entry>? Node { get; set; }
    internal Reads Dirty { get; set; }
    internal long SnapshotVersion { get; set; } = -1;
    internal SessionMetricsUpdate? Latest { get; set; }
  }

  private sealed class Subscription(SessionMetricsPublisher owner, Entry entry, Action<SessionMetricsUpdate> listener)
      : IDisposable {
    public void Dispose() => owner.Remove(entry, listener);
  }
}
