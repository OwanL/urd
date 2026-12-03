using System.Threading.Channels;

namespace Urd.Core.TranscriptProjection;

// Work descriptors contain no source bodies, anchors or waiter registrations.
// The exact lane never shares a formatter permit or an admission wait with viewport work.
internal sealed class TranscriptExactQueue : IAsyncDisposable {
  private const int Capacity = 16;
  private const int WarmCapacity = 4;
  private const int RecentCapacity = 128;
  private readonly Lock gate = new();
  private readonly LinkedList<Job> waiting = new();
  private readonly LinkedList<(TranscriptExactKey Key, TranscriptProjectionError? Error, long Version)> outcomes = new();
  private readonly HashSet<Guid> retractions = new();
  private readonly Channel<bool> wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { SingleReader = true });
  private readonly CancellationTokenSource stopping = new();
  private readonly Func<TranscriptExactKey, CancellationToken, Task<TranscriptProjectionError?>> rebuild;
  private readonly Action<Guid?> retract;
  private readonly Task worker;
  private bool retractAll;
  private TranscriptExactKey? active;
  private Action<TranscriptExactCompletion>? completedHandlers;
  private Action<TranscriptExactCompletion>? readChangedHandlers;
  private long version;
  private bool disposed;

  internal TranscriptExactQueue(Func<TranscriptExactKey, CancellationToken, Task<TranscriptProjectionError?>> rebuild,
      Action<Guid?> retract) {
    this.rebuild = rebuild;
    this.retract = retract;
    worker = Task.Run(WorkAsync, CancellationToken.None);
  }

  internal event Action<TranscriptExactCompletion> Completed {
    add { lock (gate) completedHandlers += value; }
    remove { lock (gate) completedHandlers -= value; }
  }
  internal event Action<TranscriptExactCompletion> ReadChanged {
    add { lock (gate) readChangedHandlers += value; }
    remove { lock (gate) readChangedHandlers -= value; }
  }
  internal long Version => Volatile.Read(ref version);

  internal bool Knows(TranscriptExactKey key) {
    lock (gate)
      return active == key || waiting.Any(job => job.Key == key) || FindOutcome(key) is not null;
  }

  internal TranscriptWindowResult Request(TranscriptExactKey key, bool warm, bool retry, long observedVersion,
      bool cacheBusy = false) {
    var deferred = new TranscriptWindowResult.Deferred(key);
    lock (gate) {
      if (disposed)
        return new TranscriptWindowResult.Unavailable(key, new(TranscriptProjectionErrorReason.Disposed, false));
      if (FindOutcome(key) is { } done) {
        outcomes.Remove(done);
        outcomes.AddLast(done);
        if (done.Value.Error is { } error) {
          if (!retry || !error.Retryable)
            return new TranscriptWindowResult.Unavailable(key, error);
          outcomes.Remove(done);
        } else if (done.Value.Version > observedVersion) {
          return deferred;
        }
      }
      if (cacheBusy || (active is { } running && (running == key
          || (running.SessionId == key.SessionId && running.EntryOrder == key.EntryOrder && IsOlder(key, running)))))
        return deferred;
      var queued = FindWaiting(key.SessionId);
      if (queued is not null && queued.Value.Key.EntryOrder == key.EntryOrder) {
        Job prior = queued.Value;
        if (IsOlder(key, prior.Key) || (warm && !prior.Warm))
          return deferred;
        // Preserve demand order. A promotion joins the back of the demand queue.
        if (prior.Warm && !warm) {
          waiting.Remove(queued);
          waiting.AddLast(new Job(key, false));
        } else {
          queued.Value = new(key, warm);
        }
        return deferred;
      }
      // One waiting descriptor per session. The active job is separate. A
      // visible request may displace speculation, but not another visible seek.
      if (queued is not null) {
        if (warm || !queued.Value.Warm)
          return deferred;
        waiting.Remove(queued);
      }
      if (warm && waiting.Count(job => job.Warm) >= WarmCapacity)
        return deferred;
      if (waiting.Count == Capacity) {
        var hint = warm ? null : waiting.FirstOrDefault(job => job.Warm);
        if (hint is null)
          return deferred;
        waiting.Remove(hint);
      }
      waiting.AddLast(new Job(key, warm));
      wake.Writer.TryWrite(true);
      return deferred;
    }
  }

  private static bool IsOlder(TranscriptExactKey candidate, TranscriptExactKey prior) {
    long revision = candidate.Facts.From.Message.HistoryRevision;
    long priorRevision = prior.Facts.From.Message.HistoryRevision;
    if (revision != priorRevision)
      return revision < priorRevision;
    long end = candidate.Facts.AvailableThrough.SegmentIndex;
    long priorEnd = prior.Facts.AvailableThrough.SegmentIndex;
    return end < priorEnd || (end == priorEnd && ((!candidate.Facts.IsClosed && prior.Facts.IsClosed)
        || (!candidate.Facts.FinalOutputCommitted && prior.Facts.FinalOutputCommitted)));
  }

  private LinkedListNode<Job>? FindWaiting(Guid sessionId) {
    for (var node = waiting.First; node is not null; node = node.Next) {
      if (node.Value.Key.SessionId == sessionId)
        return node;
    }
    return null;
  }

  private LinkedListNode<(TranscriptExactKey Key, TranscriptProjectionError? Error, long Version)>? FindOutcome(TranscriptExactKey key) {
    for (var node = outcomes.Last; node is not null; node = node.Previous) {
      if (node.Value.Key == key)
        return node;
    }
    return null;
  }

  // Called with gate held so completing a job and freeing the next admission slot
  // are a single transition for reconciling callers.
  private TranscriptExactKey? ReserveNext() {
    if (disposed || waiting.Count == 0)
      return null;
    Job next = waiting.FirstOrDefault(job => !job.Warm) ?? waiting.First!.Value;
    waiting.Remove(next);
    return active = next.Key;
  }

  // Retraction is already authoritative in the source database. Sweeping the
  // disposable cache is deferred to this lane, not the ordinary warm loop.
  internal void Retract(Guid? sessionId) {
    lock (gate) {
      if (disposed)
        return;
      if (sessionId is null || retractions.Count >= Capacity) {
        retractAll = true;
        retractions.Clear();
      } else if (!retractAll) {
        retractions.Add(sessionId.Value);
      }
      wake.Writer.TryWrite(true);
    }
  }

  private void Sweep() {
    Guid?[] sessions;
    lock (gate) {
      sessions = retractAll ? [null] : retractions.Select(session => (Guid?)session).ToArray();
      retractAll = false;
      retractions.Clear();
    }
    foreach (Guid? session in sessions)
      retract(session);
  }

  private async Task WorkAsync() {
    while (await wake.Reader.WaitToReadAsync(CancellationToken.None)) {
      wake.Reader.TryRead(out _);
      Sweep();
      TranscriptExactKey? next;
      lock (gate) next = ReserveNext();
      while (next is { } key) {
        TranscriptProjectionError? outcome;
        try {
          stopping.Token.ThrowIfCancellationRequested();
          outcome = await rebuild(key, stopping.Token);
        } catch (OperationCanceledException) when (stopping.IsCancellationRequested) {
          outcome = new(TranscriptProjectionErrorReason.Disposed, false);
        } catch (Exception error) when (error is not OutOfMemoryException) {
          outcome = new(TranscriptProjectionErrorReason.WorkerFailed, true);
        }
        Sweep();
        next = CompleteAndReserveNext(key, outcome);
      }
    }
  }

  private TranscriptExactKey? CompleteAndReserveNext(TranscriptExactKey key, TranscriptProjectionError? outcome) {
    long completed;
    Action<TranscriptExactCompletion>? handlers;
    TranscriptExactKey? next;
    lock (gate) {
      active = null;
      completed = Interlocked.Increment(ref version);
      outcomes.AddLast((key, outcome, completed));
      if (outcomes.Count > RecentCapacity)
        outcomes.RemoveFirst();
      next = ReserveNext();
      handlers = completedHandlers + readChangedHandlers;
    }
    Notify(handlers, new(key.SessionId, completed));
    return next;
  }

  // A cache turn can make a completed generation readable without another worker outcome.
  internal void NotifyCacheReadable() {
    Action<TranscriptExactCompletion>? handlers;
    long available;
    lock (gate) {
      if (disposed)
        return;
      available = Interlocked.Increment(ref version);
      handlers = readChangedHandlers;
    }
    Notify(handlers, new(Guid.Empty, available));
  }

  private static void Notify(Action<TranscriptExactCompletion>? handlers, TranscriptExactCompletion notice) {
    // Callbacks only enqueue reconciliation; exceptions cannot strand the queue.
    if (handlers is null)
      return;
    foreach (var handler in Delegate.EnumerateInvocationList(handlers)) {
      try {
        handler(notice);
      } catch (Exception error) when (error is not OutOfMemoryException) {
        // State and version are still available to reconciliation.
      }
    }
  }

  public async ValueTask DisposeAsync() {
    lock (gate) {
      disposed = true;
      waiting.Clear();
      retractions.Clear();
      retractAll = false;
      wake.Writer.TryComplete();
    }
    await stopping.CancelAsync();
    try {
      await worker;
    } finally {
      stopping.Dispose();
    }
  }

  private sealed record Job(TranscriptExactKey Key, bool Warm);
}
