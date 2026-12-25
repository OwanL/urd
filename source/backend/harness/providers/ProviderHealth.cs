using System.Collections.Immutable;

namespace Urd.Core.Providers;

// Coordinates inference admissions for one saved connection. No probes run without a waiting request.
internal sealed class ProviderHealth(TimeProvider clock, Func<double> jitter, Action? onAttention = null) {
  private const int TripThreshold = 3;
  private static readonly TimeSpan failureWindow = TimeSpan.FromSeconds(30);
  internal static readonly TimeSpan OutageWindow = TimeSpan.FromMinutes(10);
  private static readonly TimeSpan rampInterval = TimeSpan.FromSeconds(10);
  private readonly Lock gate = new();
  private readonly Queue<long> recentFailures = new(TripThreshold);
  private readonly LinkedList<Waiter> waiting = [];
  private Dictionary<Guid, int>? waitingByAgent;
  private Dictionary<Attempt, DateTimeOffset>? slowStreams;
  private Dictionary<Attempt, ProviderHealthRetry>? retries;
  private long? lastProgress, firstFailure;
  private ProviderHealthState state;
  private (ProviderFailure Reason, int? HttpStatus)? lastFailure;
  private DateTimeOffset? downSince, lastUsefulProgressAt, publishedRetryAt;
  private (long Start, TimeSpan Delay, DateTimeOffset? At) retrySchedule;
  private (long Start, TimeSpan Delay)? wakeDeadline;
  private ITimer? wakeTimer;
  private int backoffSeconds = 1, inFlight, recoveryLimit;
  private bool probeInFlight, recoverySuccess, invalidated;
  private long downStarted, rampStarted, recoveryStage;

  internal ProviderHealthSnapshot Read() {
    lock (gate) {
      long now = clock.GetTimestamp();
      bool probeAvailable = state == ProviderHealthState.Down && !probeInFlight;
      bool probeEligible = probeAvailable && RetryDelay(now) == TimeSpan.Zero;
      var failure = downSince is not null || waiting.Any(waiter => waiter.IsRetry) ? lastFailure : null;
      return new(state, downSince, lastUsefulProgressAt,
          probeAvailable && !probeEligible ? retrySchedule.At : null,
          failure?.Reason, failure?.HttpStatus,
          waiting.Count, waitingByAgent?.ToImmutableDictionary() ?? ImmutableDictionary<Guid, int>.Empty, probeEligible) {
        ContinuousDownTime = state == ProviderHealthState.Down ? clock.GetElapsedTime(downStarted, now) : TimeSpan.Zero,
        QueuedRetryAt = ScheduledRetryAt(now),
        OutagePauseAt = waiting.Count != 0 && OutageDelay(now) is { } delay ? AtUtc(delay) : null,
        Waiters = waiting.Where(waiter => waiter.AgentId is not null)
            .Select(waiter => new ProviderHealthWait(waiter.AgentId!.Value, waiter.RetryAttempt)).ToImmutableArray(),
        Retries = retries?.Values.ToArray() ?? [],
        SlowStreams = slowStreams?.Select(item =>
            new ProviderHealthSlowStream(item.Key.AgentId!.Value, item.Value)).ToArray() ?? []
      };
    }
  }

  // Recovering connections can take new work through the ramp's normal admission queue.
  internal bool IsDown() {
    lock (gate)
      return !invalidated && state == ProviderHealthState.Down;
  }

  internal Task<Attempt> EnterAsync(Guid? agentId, int? retryAttempt,
      bool immediateFallback, Func<DateTimeOffset?, Task>? publishRetry, CancellationToken cancellationToken,
      Action<ProviderWaitReason?, DateTimeOffset?>? observeWait = null) {
    bool isRetry = retryAttempt is not null;
    Waiter waiter;
    bool notify;
    lock (gate) {
      cancellationToken.ThrowIfCancellationRequested();
      ThrowIfInvalidated();
      long now = clock.GetTimestamp();
      AdvanceRamp(now);
      // Fresh work on an idle connection, once eligible after a cooldown, need not inherit
      // an exhausted outage. A retry still owns its prior streak.
      if (!isRetry && inFlight == 0 && waiting.Count == 0 && RetryDelay(now) == TimeSpan.Zero
          && (state == ProviderHealthState.Healthy || OutageDelay(now) == TimeSpan.Zero))
        firstFailure = null;
      if (waiting.Count != 0)
        Dispatch(now);
      if (AdmissionDelay(now, isRetry, immediateFallback) == TimeSpan.Zero)
        return Task.FromResult(Admit(agentId));

      notify = !NeedsAttention;
      waiter = new(agentId, retryAttempt, immediateFallback, publishRetry is not null, observeWait, cancellationToken);
      waiter.Node = waiting.AddLast(waiter);
      waiter.Observe(WaitReason(), ScheduledRetryAt(now));
      if (agentId is { } id) {
        waitingByAgent ??= [];
        waitingByAgent[id] = waitingByAgent.GetValueOrDefault(id) + 1;
      }
      if (OutageDelay(now) == TimeSpan.Zero)
        ExpireWaiters();
      ScheduleWake(now);
    }
    if (notify) onAttention?.Invoke();
    return WaitForAdmissionAsync(waiter, publishRetry);
  }

  internal void Invalidate() {
    bool notify;
    lock (gate) {
      invalidated = true;
      notify = slowStreams is not null || retries is not null;
      slowStreams = null;
      retries = null;
      while (waiting.First is { } node) {
        Remove(node.Value);
        node.Value.Changed.TrySetResult();
      }
      SetWakeDeadline(null, clock.GetTimestamp());
    }
    if (notify) onAttention?.Invoke();
  }

  private async Task<Attempt> WaitForAdmissionAsync(Waiter waiter, Func<DateTimeOffset?, Task>? publishRetry) {
    DateTimeOffset? published = null;
    bool claimed = false;
    try {
      while (true) {
        Task signal;
        Attempt? admitted;
        DateTimeOffset? retryAt;
        lock (gate) {
          waiter.Token.ThrowIfCancellationRequested();
          ThrowIfInvalidated();
          long now = clock.GetTimestamp();
          admitted = waiter.Admitted;
          if (waiter.Expired)
            throw new OutageException(lastFailure?.Reason ?? ProviderFailure.ProviderUnavailable);
          retryAt = admitted is null && waiter.PublishRetry ? ScheduledRetryAt(now) : null;
          signal = waiter.Changed.Task;
        }
        if (publishRetry is not null && retryAt != published) {
          published = retryAt;
          await publishRetry(retryAt);
          continue;
        }
        if (admitted is not null) {
          claimed = true;
          return admitted;
        }
        await signal.WaitAsync(waiter.Token);
      }
    } finally {
      Attempt? abandoned;
      lock (gate) {
        if (Remove(waiter))
          ScheduleWake(clock.GetTimestamp());
        abandoned = claimed ? null : waiter.Admitted;
      }
      abandoned?.Dispose();
      if (published is not null && publishRetry is not null)
        await publishRetry(null);
    }
  }

  private void ThrowIfInvalidated() {
    if (invalidated)
      throw new InvalidatedException();
  }

  private Attempt Admit(Guid? agentId) {
    bool probe = state == ProviderHealthState.Down;
    probeInFlight |= probe;
    inFlight++;
    return new(this, probe, state == ProviderHealthState.Recovering ? recoveryStage : null, agentId);
  }

  private void ReportRetry(Attempt attempt, string reason) {
    if (attempt.AgentId is not { } agentId) return;
    lock (gate) {
      if (invalidated || attempt.IsFinished) return;
      (retries ??= [])[attempt] = new(agentId, reason);
    }
    onAttention?.Invoke();
  }

  private void SetSlowStream(Attempt attempt, DateTimeOffset? pauseAt) {
    if (attempt.AgentId is null) return;
    bool notify = false;
    lock (gate) {
      if (invalidated || attempt.IsFinished) return;
      if (pauseAt is { } deadline) {
        slowStreams ??= [];
        if (!slowStreams.TryGetValue(attempt, out DateTimeOffset current) || current != deadline) {
          slowStreams[attempt] = deadline;
          notify = true;
        }
      } else if (slowStreams?.Remove(attempt) == true) {
        notify = true;
        if (slowStreams.Count == 0)
          slowStreams = null;
      }
    }
    if (notify) onAttention?.Invoke();
  }

  // Null means a slot must finish (or the state must change) before another request can enter.
  private TimeSpan? AdmissionDelay(long now, bool isRetry, bool immediateFallback) => state switch {
    ProviderHealthState.Down => probeInFlight ? null : RetryDelay(now),
    ProviderHealthState.Recovering when inFlight >= recoveryLimit => null,
    ProviderHealthState.Healthy when isRetry && !immediateFallback => RetryDelay(now),
    _ => TimeSpan.Zero
  };

  private ProviderWaitReason WaitReason() => state switch {
    ProviderHealthState.Down when probeInFlight => ProviderWaitReason.ProbeInFlight,
    ProviderHealthState.Recovering => ProviderWaitReason.RecoveryCapacity,
    _ => ProviderWaitReason.RetryDelay
  };

  private DateTimeOffset? ScheduledRetryAt(long now) => state != ProviderHealthState.Recovering && !probeInFlight
      && RetryDelay(now) > TimeSpan.Zero ? retrySchedule.At : null;

  private TimeSpan RetryDelay(long now) => RemainingDelay(retrySchedule.Start, retrySchedule.Delay, now);

  private long? OutageStart => firstFailure is { } failure ? Math.Max(lastProgress ?? failure, failure) : null;

  private TimeSpan? OutageDelay(long now) => OutageStart is { } start
      ? RemainingDelay(start, OutageWindow, now) : null;

  private TimeSpan RampDelay(long now) => RemainingDelay(rampStarted, rampInterval, now);

  private TimeSpan RemainingDelay(long start, TimeSpan delay, long now) {
    TimeSpan elapsed = clock.GetElapsedTime(start, now);
    return elapsed < delay ? delay - elapsed : TimeSpan.Zero;
  }

  private DateTimeOffset AtUtc(TimeSpan delay) {
    DateTimeOffset now = clock.GetUtcNow();
    return delay >= DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + delay;
  }

  private bool Remove(Waiter waiter) {
    if (waiter.Node is not { } node) return false;
    waiting.Remove(node);
    waiter.Node = null;
    waiter.Observe(null, null);
    if (waiting.Count == 0) {
      waitingByAgent = null;
    } else if (waiter.AgentId is { } id && waitingByAgent is { } counts) {
      int count = counts[id] - 1;
      if (count == 0)
        counts.Remove(id);
      else
        counts[id] = count;
    }
    return true;
  }

  private void RecordProgress() {
    lock (gate) {
      if (invalidated) return;
      long now = clock.GetTimestamp();
      RecordProgress(now);
      if (waiting.Count != 0)
        ScheduleWake(now);
    }
  }

  private void RecordProgress(long now) {
    if (OutageDelay(now) == TimeSpan.Zero)
      ExpireWaiters();
    lastProgress = now;
    lastUsefulProgressAt = clock.GetUtcNow();
  }

  // Wake idle observers only on entry. While down or queued they already track recovery.
  private bool NeedsAttention => state == ProviderHealthState.Down || waiting.Count != 0;

  private void FinishAttempt(Attempt attempt, bool probe, long? stage, bool succeeded, ProviderOperationException? failure) {
    bool notify;
    lock (gate) {
      inFlight--;
      if (invalidated) return;
      notify = retries?.Remove(attempt) == true;
      if (retries?.Count == 0)
        retries = null;
      notify |= slowStreams?.Remove(attempt) == true;
      if (slowStreams?.Count == 0)
        slowStreams = null;
      long now = clock.GetTimestamp();
      bool wasActive = NeedsAttention;
      // The result belongs to the state at completion, not to the last state an observer read.
      AdvanceRamp(now);
      if (probe)
        probeInFlight = false;
      if (failure?.FailureKind == ProviderFailureKind.Transient)
        RecordFailure(now, probe, failure);
      if (succeeded) {
        RecordProgress(now);
        // A concurrent reply renews progress but cannot erase the deadline of a retry
        // still in cooldown, including one about to enter the queue.
        if (state == ProviderHealthState.Healthy && waiting.Count == 0 && RetryDelay(now) == TimeSpan.Zero)
          firstFailure = null;
        // An older in-flight request can extend Retry-After while a probe is running.
        if (probe && RetryDelay(now) == TimeSpan.Zero) {
          state = ProviderHealthState.Recovering;
          rampStarted = now;
          recoveryLimit = 1;
          recoveryStage++;
          recoverySuccess = true;
        } else if (state == ProviderHealthState.Recovering && stage == recoveryStage) {
          recoverySuccess = true;
          AdvanceRamp(now);
        }
      }
      Dispatch(now);
      notify |= !wasActive && NeedsAttention;
    }
    if (notify) onAttention?.Invoke();
  }

  private void RecordFailure(long now, bool probe, ProviderOperationException failure) {
    firstFailure ??= now;
    lastFailure = (failure.Failure, failure.DiagnosticCause?.HttpStatus);
    if (state == ProviderHealthState.Healthy) {
      while (recentFailures.TryPeek(out long first) && clock.GetElapsedTime(first, now) >= failureWindow)
        recentFailures.Dequeue();
      recentFailures.Enqueue(now);
      bool rateLimit = failure.Failure == ProviderFailure.RateLimited && failure.RetryAfter > TimeSpan.Zero;
      if (recentFailures.Count < TripThreshold && !rateLimit) {
        ScheduleRetry(now, failure, backoff: false);
        return;
      }
      recentFailures.Clear();
    }
    if (state != ProviderHealthState.Down) {
      downSince = clock.GetUtcNow();
      downStarted = now;
    }
    bool newBackoff = state != ProviderHealthState.Down || probe;
    state = ProviderHealthState.Down;
    if (newBackoff || failure.RetryAfter > TimeSpan.Zero)
      ScheduleRetry(now, failure, newBackoff);
  }

  private void ScheduleRetry(long now, ProviderOperationException failure, bool backoff) {
    int seconds = backoff ? backoffSeconds : 1;
    TimeSpan delay = backoff || state == ProviderHealthState.Healthy
        ? TimeSpan.FromSeconds(seconds * (0.5 + 0.5 * jitter())) : TimeSpan.Zero;
    if (backoff)
      backoffSeconds = Math.Min(2 * backoffSeconds, 60);
    if (failure.RetryAfter is { } minimum && minimum > delay)
      delay = minimum;
    if (delay > RetryDelay(now))
      retrySchedule = (now, delay, AtUtc(delay));
  }

  private void AdvanceRamp(long now) {
    if (state != ProviderHealthState.Recovering || !recoverySuccess || RampDelay(now) > TimeSpan.Zero) return;
    if (recoveryLimit < 8) {
      recoveryLimit *= 2;
      recoveryStage++;
      recoverySuccess = false;
      rampStarted = now;
    } else {
      if (OutageDelay(now) == TimeSpan.Zero)
        ExpireWaiters();
      state = ProviderHealthState.Healthy;
      downSince = null;
      firstFailure = null;
      lastFailure = null;
      backoffSeconds = 1;
      retrySchedule = default;
    }
  }

  private void Dispatch(long now) {
    if (OutageDelay(now) == TimeSpan.Zero)
      ExpireWaiters();
    for (var node = waiting.First; node is not null;) {
      Waiter waiter = node.Value;
      node = node.Next;
      if (AdmissionDelay(now, waiter.IsRetry, waiter.ImmediateFallback) != TimeSpan.Zero) {
        if (state != ProviderHealthState.Healthy) break;
        continue;
      }
      // Reserve the slot before waking its owner; other waiters need not race for it.
      if (!waiter.Token.IsCancellationRequested)
        waiter.Admitted = Admit(waiter.AgentId);
      Remove(waiter);
      waiter.Changed.TrySetResult();
    }
    DateTimeOffset? retryAt = ScheduledRetryAt(now);
    if (waiting.Count != 0) {
      ProviderWaitReason reason = WaitReason();
      foreach (Waiter waiter in waiting)
        waiter.Observe(reason, retryAt);
    }
    if (retryAt != publishedRetryAt) {
      publishedRetryAt = retryAt;
      // Update active countdowns without letting their owners contend for admission.
      foreach (Waiter waiter in waiting) {
        if (waiter.PublishRetry)
          waiter.Notify();
      }
    }
    ScheduleWake(now);
  }

  private void ExpireWaiters() {
    while (waiting.First is { Value: var waiter }) {
      waiter.Expired = true;
      Remove(waiter);
      waiter.Changed.TrySetResult();
    }
  }

  private void ScheduleWake(long now) {
    (long Start, TimeSpan Delay)? deadline = null;
    if (state == ProviderHealthState.Recovering && recoverySuccess)
      deadline = (rampStarted, rampInterval);
    else if (waiting.Count != 0 && !probeInFlight && RetryDelay(now) > TimeSpan.Zero)
      deadline = (retrySchedule.Start, retrySchedule.Delay);
    if (waiting.Count != 0 && OutageStart is { } start
        && (deadline is not { } due || OutageDelay(now) < RemainingDelay(due.Start, due.Delay, now)))
      deadline = (start, OutageWindow);
    SetWakeDeadline(deadline, now);
  }

  private void SetWakeDeadline((long Start, TimeSpan Delay)? deadline, long now) {
    if (deadline == wakeDeadline) return;
    wakeTimer?.Dispose();
    wakeTimer = null;
    wakeDeadline = deadline;
    if (deadline is { } due) {
      TimeSpan delay = RoundUp(RemainingDelay(due.Start, due.Delay, now));
      wakeTimer = clock.CreateTimer(static owner => ((ProviderHealth)owner!).OnWake(), this, delay, Timeout.InfiniteTimeSpan);
    }
  }

  private void OnWake() {
    lock (gate) {
      if (invalidated) return;
      long now = clock.GetTimestamp();
      SetWakeDeadline(null, now);
      AdvanceRamp(now);
      Dispatch(now);
    }
  }

  private static TimeSpan RoundUp(TimeSpan delay) => TimeSpan.FromMilliseconds(Math.Ceiling(delay.TotalMilliseconds));

#pragma warning disable S3871 // This signal is consumed by ProviderRequests and never crosses the provider API.
  internal sealed class InvalidatedException : Exception;
  internal sealed class OutageException(ProviderFailure reason) : Exception {
    internal ProviderFailure Reason { get; } = reason;
  }
#pragma warning restore S3871

  private sealed class Waiter(Guid? agentId, int? retryAttempt, bool immediateFallback,
      bool publishRetry, Action<ProviderWaitReason?, DateTimeOffset?>? observeWait, CancellationToken token) {
    private (ProviderWaitReason? Reason, DateTimeOffset? RetryAt) observedWait;
    internal Guid? AgentId { get; } = agentId;
    internal int? RetryAttempt { get; } = retryAttempt;
    internal bool IsRetry => RetryAttempt is not null;
    internal bool ImmediateFallback { get; } = immediateFallback;
    internal bool PublishRetry { get; } = publishRetry;
    internal CancellationToken Token { get; } = token;
    internal LinkedListNode<Waiter>? Node { get; set; }
    internal Attempt? Admitted { get; set; }
    internal bool Expired { get; set; }
    internal TaskCompletionSource Changed { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal void Observe(ProviderWaitReason? reason, DateTimeOffset? retryAt) {
      if (observeWait is null || observedWait == (reason, retryAt)) return;
      observedWait = (reason, retryAt);
      observeWait(reason, retryAt);
    }

    internal void Notify() {
      Changed.TrySetResult();
      Changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
  }

  // Dispose without a result on caller cancellation, a permanent rejection or an abandoned stream.
  internal sealed class Attempt(ProviderHealth health, bool isProbe, long? recoveryStage, Guid? agentId) : IDisposable {
    private int finished;
    internal bool IsProbe { get; } = isProbe;
    internal Guid? AgentId { get; } = agentId;
    internal bool IsFinished => Volatile.Read(ref finished) != 0;

    internal void RecordProgress() => health.RecordProgress();
    internal void SetSlowStream(DateTimeOffset? pauseAt) => health.SetSlowStream(this, pauseAt);
    internal void ReportRetry(string reason) => health.ReportRetry(this, reason);

    internal void Succeed() => Finish(succeeded: true, null);
    internal void Fail(ProviderOperationException failure) => Finish(succeeded: false, failure);
    public void Dispose() => Finish(succeeded: false, null);

    private void Finish(bool succeeded, ProviderOperationException? failure) {
      if (Interlocked.Exchange(ref finished, 1) != 0) return;
      health.FinishAttempt(this, IsProbe, recoveryStage, succeeded, failure);
    }
  }
}
