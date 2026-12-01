using System.Collections.Immutable;

namespace Urd.Core.Providers;

// Coordinates inference admissions for one saved connection. No probes run without a waiting request.
internal sealed class ProviderHealth(TimeProvider clock, Func<double> jitter) {
  private const int TripThreshold = 3;
  private static readonly TimeSpan failureWindow = TimeSpan.FromSeconds(30);
  private static readonly TimeSpan rampInterval = TimeSpan.FromSeconds(10);
  private readonly Lock gate = new();
  private readonly Queue<long> recentFailures = new(TripThreshold);
  private readonly LinkedList<Waiter> waiting = [];
  private Dictionary<Guid, int>? waitingByAgent;
  private Waiter? firstExpiring;
  private ProviderHealthState state;
  private (ProviderFailure Reason, int? HttpStatus)? lastFailure;
  private DateTimeOffset? downSince, lastUsefulProgressAt, publishedRetryAt;
  private (long Start, TimeSpan Delay, DateTimeOffset? At) retrySchedule;
  private (long Start, TimeSpan Delay)? wakeDeadline;
  private ITimer? wakeTimer;
  private int backoffSeconds = 1, inFlight, recoveryLimit;
  private bool probeInFlight, recoverySuccess, invalidated;
  private long rampStarted, recoveryStage;

  internal ProviderHealthSnapshot Read() {
    lock (gate)
      return new(state, downSince, lastUsefulProgressAt,
          state == ProviderHealthState.Down && !probeInFlight ? retrySchedule.At : null,
          downSince is null ? null : lastFailure?.Reason, downSince is null ? null : lastFailure?.HttpStatus,
          waiting.Count, waitingByAgent?.ToImmutableDictionary() ?? ImmutableDictionary<Guid, int>.Empty);
  }

  // Check the known wait before the caller retracts a failed stream. Admission rechecks after retraction.
  internal void CheckRetry(ProviderAdmissionBudget retry, bool immediateFallback) {
    lock (gate) {
      // A replaced grant has no relevant schedule; the retry will check the new tracker.
      if (invalidated) return;
      long now = clock.GetTimestamp();
      if (AdvanceRamp(now))
        Dispatch(now);
      retry.RequireTimeFor(AdmissionDelay(now, isRetry: true, immediateFallback) ?? TimeSpan.Zero);
    }
  }

  internal Task<Attempt> EnterAsync(Guid? agentId, ProviderAdmissionBudget budget, bool isRetry,
      bool immediateFallback, Func<DateTimeOffset?, Task>? publishRetry, CancellationToken cancellationToken) {
    Waiter waiter;
    lock (gate) {
      cancellationToken.ThrowIfCancellationRequested();
      ThrowIfInvalidated();
      long now = clock.GetTimestamp();
      if (AdvanceRamp(now) || waiting.First is { Value: var first }
          && AdmissionDelay(now, first.IsRetry, first.ImmediateFallback) == TimeSpan.Zero)
        Dispatch(now);
      TimeSpan? delay = AdmissionDelay(now, isRetry, immediateFallback);
      if (delay == TimeSpan.Zero) {
        budget.RequireTimeFor(TimeSpan.Zero);
        return Task.FromResult(Admit());
      }
      budget.StartWaiting(lastFailure?.Reason ?? ProviderFailure.ProviderUnavailable);
      budget.RequireTimeFor(isRetry && state != ProviderHealthState.Recovering ? delay.GetValueOrDefault() : TimeSpan.Zero);
      waiter = new(agentId, budget, isRetry, immediateFallback, publishRetry is not null, cancellationToken);
      if (firstExpiring is null || budget.RemainingAt(now) < firstExpiring.Budget.RemainingAt(now))
        firstExpiring = waiter;
      waiter.Node = waiting.AddLast(waiter);
      if (agentId is { } id) {
        waitingByAgent ??= [];
        waitingByAgent[id] = waitingByAgent.GetValueOrDefault(id) + 1;
      }
      ScheduleWake(now);
    }
    return WaitForAdmissionAsync(waiter, publishRetry);
  }

  internal void Invalidate() {
    lock (gate) {
      invalidated = true;
      while (waiting.First is { } node) {
        Remove(node.Value);
        node.Value.Changed.TrySetResult();
      }
      SetWakeDeadline(null, clock.GetTimestamp());
    }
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
          waiter.Budget.RequireTimeFor(admitted is null && waiter.IsRetry && state != ProviderHealthState.Recovering
              ? AdmissionDelay(now, true, waiter.ImmediateFallback).GetValueOrDefault() : TimeSpan.Zero);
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

  private Attempt Admit() {
    bool probe = state == ProviderHealthState.Down;
    probeInFlight |= probe;
    inFlight++;
    return new(this, probe, state == ProviderHealthState.Recovering ? recoveryStage : null);
  }

  // Null means a slot must finish (or the state must change) before another request can enter.
  private TimeSpan? AdmissionDelay(long now, bool isRetry, bool immediateFallback) => state switch {
    ProviderHealthState.Down => probeInFlight ? null : RetryDelay(now),
    ProviderHealthState.Recovering when inFlight >= recoveryLimit => null,
    ProviderHealthState.Healthy when isRetry && !immediateFallback => RetryDelay(now),
    _ => TimeSpan.Zero
  };

  private DateTimeOffset? ScheduledRetryAt(long now) => state != ProviderHealthState.Recovering && !probeInFlight
      && RetryDelay(now) > TimeSpan.Zero ? retrySchedule.At : null;

  private TimeSpan RetryDelay(long now) => RemainingDelay(retrySchedule.Start, retrySchedule.Delay, now);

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
    if (firstExpiring == waiter)
      firstExpiring = null;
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
      if (!invalidated)
        lastUsefulProgressAt = clock.GetUtcNow();
    }
  }

  private void FinishAttempt(bool probe, long? stage, bool succeeded, ProviderOperationException? failure) {
    lock (gate) {
      inFlight--;
      if (invalidated) return;
      long now = clock.GetTimestamp();
      // The result belongs to the state at completion, not to the last state an observer read.
      AdvanceRamp(now);
      if (probe)
        probeInFlight = false;
      if (failure?.FailureKind == ProviderFailureKind.Transient)
        RecordFailure(now, probe, failure);
      if (succeeded) {
        lastUsefulProgressAt = clock.GetUtcNow();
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
    }
  }

  private void RecordFailure(long now, bool probe, ProviderOperationException failure) {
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
      downSince = clock.GetUtcNow();
      recentFailures.Clear();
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

  private bool AdvanceRamp(long now) {
    if (state != ProviderHealthState.Recovering || !recoverySuccess || RampDelay(now) > TimeSpan.Zero) return false;
    if (recoveryLimit < 8) {
      recoveryLimit *= 2;
      recoveryStage++;
      recoverySuccess = false;
      rampStarted = now;
    } else {
      state = ProviderHealthState.Healthy;
      downSince = null;
      lastFailure = null;
      backoffSeconds = 1;
      retrySchedule = default;
    }
    return true;
  }

  private void Dispatch(long now) {
    if (firstExpiring?.Budget.RemainingAt(now) <= TimeSpan.Zero)
      ExpireWaiters(now);
    for (var node = waiting.First; node is not null;) {
      Waiter waiter = node.Value;
      node = node.Next;
      if (AdmissionDelay(now, waiter.IsRetry, waiter.ImmediateFallback) != TimeSpan.Zero) {
        if (state != ProviderHealthState.Healthy) break;
        continue;
      }
      // Reserve the slot before waking its owner; other waiters need not race for it.
      if (!waiter.Token.IsCancellationRequested && waiter.Budget.RemainingAt(now) > TimeSpan.Zero)
        waiter.Admitted = Admit();
      Remove(waiter);
      waiter.Changed.TrySetResult();
    }
    DateTimeOffset? retryAt = ScheduledRetryAt(now);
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

  private void ExpireWaiters(long now) {
    for (var node = waiting.First; node is not null;) {
      Waiter waiter = node.Value;
      node = node.Next;
      if (waiter.Budget.RemainingAt(now) <= TimeSpan.Zero) {
        Remove(waiter);
        waiter.Changed.TrySetResult();
      }
    }
  }

  private void ScheduleWake(long now) {
    (long Start, TimeSpan Delay)? deadline = null;
    if (state == ProviderHealthState.Recovering && recoverySuccess)
      deadline = (rampStarted, rampInterval);
    else if (waiting.Count != 0 && !probeInFlight && RetryDelay(now) > TimeSpan.Zero)
      deadline = (retrySchedule.Start, retrySchedule.Delay);
    if (firstExpiring is null && waiting.Count != 0)
      firstExpiring = FindFirstExpiring(now);
    if (firstExpiring is { } earliest && (deadline is not { } due
        || earliest.Budget.RemainingAt(now) < RemainingDelay(due.Start, due.Delay, now)))
      deadline = earliest.Budget.Deadline;
    SetWakeDeadline(deadline, now);
  }

  private Waiter? FindFirstExpiring(long now) => waiting.MinBy(waiter => waiter.Budget.RemainingAt(now));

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
#pragma warning restore S3871

  private sealed class Waiter(Guid? agentId, ProviderAdmissionBudget budget, bool isRetry, bool immediateFallback,
      bool publishRetry, CancellationToken token) {
    internal Guid? AgentId { get; } = agentId;
    internal ProviderAdmissionBudget Budget { get; } = budget;
    internal bool IsRetry { get; } = isRetry;
    internal bool ImmediateFallback { get; } = immediateFallback;
    internal bool PublishRetry { get; } = publishRetry;
    internal CancellationToken Token { get; } = token;
    internal LinkedListNode<Waiter>? Node { get; set; }
    internal Attempt? Admitted { get; set; }
    internal TaskCompletionSource Changed { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal void Notify() {
      Changed.TrySetResult();
      Changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
  }

  // Dispose without a result on caller cancellation, a permanent rejection or an abandoned stream.
  internal sealed class Attempt(ProviderHealth health, bool isProbe, long? recoveryStage) : IDisposable {
    private bool finished;
    internal bool IsProbe { get; } = isProbe;

    internal void RecordProgress() => health.RecordProgress();

    internal void Succeed() => Finish(succeeded: true, null);
    internal void Fail(ProviderOperationException failure) => Finish(succeeded: false, failure);
    public void Dispose() => Finish(succeeded: false, null);

    private void Finish(bool succeeded, ProviderOperationException? failure) {
      if (finished) return;
      finished = true;
      health.FinishAttempt(IsProbe, recoveryStage, succeeded, failure);
    }
  }
}
