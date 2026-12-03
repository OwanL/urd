namespace Urd.Core.TranscriptProjection;

// Cold work shares two workers. Only one off-foreground job may run at once.
// Viewports can promote queued demand, but exact rebuilds stay off-foreground.
internal sealed class TranscriptFormatScheduler : IAsyncDisposable {
  internal const int Capacity = 2;
  private readonly Lock gate = new();
  private readonly SemaphoreSlim queueSpace = new(64);
  private readonly LinkedList<Job> waiting = new();
  private readonly Dictionary<TranscriptFormatRequest, Job> shared = new();
  private readonly HashSet<long> runningEntries = new();
  private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
  private Job? cacheFill;
  private int foregroundWindows;
  private bool stopping;

  // A window reads several rows in sequence. A moment with no queued row job
  // is not an idle formatter lane if that window still needs more rows.
  internal IDisposable PrioritizeViewport() {
    lock (gate) {
      ObjectDisposedException.ThrowIf(stopping, this);
      foregroundWindows++;
    }
    return new ViewportLease(this);
  }

  private void FinishViewport() {
    lock (gate) {
      foregroundWindows--;
      StartAvailable();
    }
  }

  internal async Task<TranscriptMessagePage> RunAsync(TranscriptFormatRequest request,
      Func<CancellationToken, TranscriptMessagePage> format, bool background, CancellationToken cancellation) {
    cancellation.ThrowIfCancellationRequested();
    Job? job;
    lock (gate) {
      ObjectDisposedException.ThrowIf(stopping, this);
      job = Join(request, background);
    }
    if (job is null) {
      await queueSpace.WaitAsync(cancellation);
      lock (gate) {
        if (stopping) {
          queueSpace.Release();
          throw new ObjectDisposedException(nameof(TranscriptFormatScheduler));
        }
        job = Join(request, background);
        if (job is null) {
          job = new(request, format, background);
          Enqueue(job);
        } else {
          queueSpace.Release();
        }
      }
    }

    try {
      return await job.Result.Task.WaitAsync(cancellation);
    } finally {
      Leave(job);
    }
  }

  // Cache filling is disposable. Never queue raw source or wait for a speculative slot.
  internal void TryWarm(TranscriptFormatRequest request, Func<CancellationToken, TranscriptMessagePage> format) {
    lock (gate) {
      if (stopping || shared.ContainsKey(request) || !queueSpace.Wait(0))
        return;
      Enqueue(new(request, format, background: true) { Waiters = 0 });
    }
  }

  private void Enqueue(Job job) {
    job.Queued = waiting.AddLast(job);
    shared.Add(job.Request, job);
    StartAvailable();
  }

  private Job? Join(TranscriptFormatRequest request, bool background) {
    if (!shared.TryGetValue(request, out var job))
      return null;
    job.Waiters++;
    if (job.Background && !background) {
      job.Background = false;
      StartAvailable();
    }
    return job;
  }

  private void Leave(Job job) {
    lock (gate) {
      if (--job.Waiters != 0 || job.Result.Task.IsCompleted)
        return;
      // Do not let a new caller join a build abandoned by every original caller.
      shared.Remove(job.Request);
      if (job.Queued is { } queued) {
        waiting.Remove(queued);
        queueSpace.Release();
        job.Result.TrySetCanceled();
        job.Cancellation.Dispose();
      } else {
        _ = job.Cancellation.CancelAsync();
      }
    }
  }

  private void StartAvailable() {
    if (cacheFill is { } filling && waiting.Any(job => !job.Background &&
        (job.Request.RebuildSettlement || runningEntries.Count == Capacity ||
            job.Request.EntryOrder == filling.Request.EntryOrder)))
      _ = filling.Cancellation.CancelAsync();
    while (!stopping && runningEntries.Count < Capacity) {
      Job? foreground = null, rebuild = null, background = null;
      for (var node = waiting.First; node is not null && foreground is null; node = node.Next) {
        Job job = node.Value;
        if (runningEntries.Contains(job.Request.EntryOrder))
          continue;
        if (job.Background) {
          if (!job.Request.CompleteCache || foregroundWindows == 0)
            background ??= job;
        } else if (job.Request.RebuildSettlement) {
          rebuild ??= job;
        } else {
          foreground = job;
        }
      }
      Job? next = foreground ?? (runningEntries.Count == 0 ? rebuild ?? background : null);
      if (next is null)
        return;
      waiting.Remove(next.Queued!);
      next.Queued = null;
      queueSpace.Release();
      runningEntries.Add(next.Request.EntryOrder);
      if (next.Request.CompleteCache)
        cacheFill = next;
      _ = Task.Run(() => Run(next), CancellationToken.None);
    }
  }

  private void Run(Job job) {
    try {
      job.Result.TrySetResult(job.Format(job.Cancellation.Token));
    } catch (OperationCanceledException) when (job.Cancellation.IsCancellationRequested) {
      job.Result.TrySetCanceled(job.Cancellation.Token);
    } catch (Exception error) {
      job.Result.TrySetException(error);
      // All callers may have left while the formatter was unwinding.
      _ = job.Result.Task.Exception;
    } finally {
      lock (gate) {
        if (shared.GetValueOrDefault(job.Request) == job)
          shared.Remove(job.Request);
        runningEntries.Remove(job.Request.EntryOrder);
        if (cacheFill == job)
          cacheFill = null;
        job.Cancellation.Dispose();
        if (stopping && runningEntries.Count == 0)
          drained.TrySetResult();
        StartAvailable();
      }
    }
  }

  public async ValueTask DisposeAsync() {
    lock (gate) {
      stopping = true;
      foreach (Job job in waiting) {
        job.Result.TrySetCanceled();
        job.Cancellation.Dispose();
        queueSpace.Release();
      }
      waiting.Clear();
      foreach (Job job in shared.Values.Where(candidate => candidate.Queued is null))
        _ = job.Cancellation.CancelAsync();
      shared.Clear();
      if (runningEntries.Count == 0)
        drained.TrySetResult();
    }
    await drained.Task;
    queueSpace.Dispose();
  }

  private sealed class ViewportLease(TranscriptFormatScheduler scheduler) : IDisposable {
    private TranscriptFormatScheduler? owner = scheduler;
    public void Dispose() => Interlocked.Exchange(ref owner, null)?.FinishViewport();
  }

  private sealed class Job(TranscriptFormatRequest request, Func<CancellationToken, TranscriptMessagePage> format,
      bool background) {
    internal TranscriptFormatRequest Request { get; } = request;
    internal Func<CancellationToken, TranscriptMessagePage> Format { get; } = format;
    internal CancellationTokenSource Cancellation { get; } = new();
    internal TaskCompletionSource<TranscriptMessagePage> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal LinkedListNode<Job>? Queued { get; set; }
    internal int Waiters { get; set; } = 1;
    internal bool Background { get; set; } = background;
  }
}
