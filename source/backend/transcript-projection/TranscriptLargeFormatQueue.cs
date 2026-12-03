using System.Threading.Channels;

namespace Urd.Core.TranscriptProjection;

// Large-format descriptors contain no source bodies or waiters. This serial lane
// never shares a permit or an admission wait with ordinary viewport formatting.
internal sealed class TranscriptLargeFormatQueue : IAsyncDisposable {
  private const int Capacity = 16;
  private const int RecentCapacity = 128;
  private readonly Lock gate = new();
  private readonly LinkedList<TranscriptProjectionKey> waiting = new();
  private readonly LinkedList<(TranscriptProjectionKey Key, TranscriptProjectionError? Error, long Version)> outcomes = new();
  private readonly HashSet<Guid> retractions = new();
  private readonly Channel<bool> wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { SingleReader = true });
  private readonly CancellationTokenSource stopping = new();
  private readonly Func<TranscriptProjectionKey, CancellationToken, Task<TranscriptProjectionError?>> format;
  private readonly Action<Guid?> retract;
  private readonly Task worker;
  private bool retractAll;
  private TranscriptProjectionKey? active;
  private Action<TranscriptProjectionCompletion>? readChangedHandlers;
  private long version;
  private bool disposed;

  internal TranscriptLargeFormatQueue(Func<TranscriptProjectionKey, CancellationToken, Task<TranscriptProjectionError?>> format,
      Action<Guid?> retract) {
    this.format = format;
    this.retract = retract;
    worker = Task.Run(WorkAsync, CancellationToken.None);
  }

  internal event Action<TranscriptProjectionCompletion> ReadChanged {
    add { lock (gate) readChangedHandlers += value; }
    remove { lock (gate) readChangedHandlers -= value; }
  }
  internal long Version => Volatile.Read(ref version);

  internal TranscriptWindowResult Request(TranscriptProjectionKey key, bool retry, long observedVersion) {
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
      if (active is { } running && (running == key
          || (running.SessionId == key.SessionId && running.EntryOrder == key.EntryOrder && IsOlder(key, running))))
        return deferred;
      var queued = FindWaiting(key.SessionId);
      if (queued is not null) {
        if (queued.Value.EntryOrder == key.EntryOrder && !IsOlder(key, queued.Value))
          queued.Value = key;
        return deferred;
      }
      if (waiting.Count == Capacity)
        return deferred;
      waiting.AddLast(key);
      wake.Writer.TryWrite(true);
      return deferred;
    }
  }

  private static bool IsOlder(TranscriptProjectionKey candidate, TranscriptProjectionKey prior) {
    long revision = candidate.Facts.From.Message.HistoryRevision;
    long priorRevision = prior.Facts.From.Message.HistoryRevision;
    if (revision != priorRevision)
      return revision < priorRevision;
    long end = candidate.Facts.AvailableThrough.SegmentIndex;
    long priorEnd = prior.Facts.AvailableThrough.SegmentIndex;
    return end < priorEnd || (end == priorEnd && ((!candidate.Facts.IsClosed && prior.Facts.IsClosed)
        || (!candidate.Facts.FinalOutputCommitted && prior.Facts.FinalOutputCommitted)));
  }

  private LinkedListNode<TranscriptProjectionKey>? FindWaiting(Guid sessionId) {
    for (var node = waiting.First; node is not null; node = node.Next) {
      if (node.Value.SessionId == sessionId)
        return node;
    }
    return null;
  }

  private LinkedListNode<(TranscriptProjectionKey Key, TranscriptProjectionError? Error, long Version)>? FindOutcome(TranscriptProjectionKey key) {
    for (var node = outcomes.Last; node is not null; node = node.Previous) {
      if (node.Value.Key == key)
        return node;
    }
    return null;
  }

  // Called with gate held so completing a job and freeing the next admission slot
  // are a single transition for reconciling callers.
  private TranscriptProjectionKey? ReserveNext() {
    if (disposed || waiting.Count == 0)
      return null;
    var next = waiting.First!.Value;
    waiting.RemoveFirst();
    return active = next;
  }

  // Retraction is already authoritative in the source database. Sweeping the
  // disposable cache is deferred to the background.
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
      TranscriptProjectionKey? next;
      lock (gate) next = ReserveNext();
      while (next is { } key) {
        TranscriptProjectionError? outcome;
        try {
          stopping.Token.ThrowIfCancellationRequested();
          outcome = await format(key, stopping.Token);
        } catch (OperationCanceledException) when (stopping.IsCancellationRequested) {
          outcome = new(TranscriptProjectionErrorReason.Disposed, false);
        } catch (Exception error) when (error is not OutOfMemoryException) {
          outcome = new(TranscriptProjectionErrorReason.BackgroundFormatFailed, true);
        }
        Sweep();
        next = CompleteAndReserveNext(key, outcome);
      }
    }
  }

  private TranscriptProjectionKey? CompleteAndReserveNext(TranscriptProjectionKey key, TranscriptProjectionError? outcome) {
    long completed;
    Action<TranscriptProjectionCompletion>? handlers;
    TranscriptProjectionKey? next;
    lock (gate) {
      active = null;
      completed = Interlocked.Increment(ref version);
      outcomes.AddLast((key, outcome, completed));
      if (outcomes.Count > RecentCapacity)
        outcomes.RemoveFirst();
      next = ReserveNext();
      handlers = readChangedHandlers;
    }
    Notify(handlers, new(key.SessionId, completed));
    return next;
  }

  private static void Notify(Action<TranscriptProjectionCompletion>? handlers, TranscriptProjectionCompletion notice) {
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
}
