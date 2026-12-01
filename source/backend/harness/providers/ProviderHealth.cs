using System.Collections.Immutable;

namespace Urd.Core.Providers;

// Coordinates inference admissions for one saved connection. No probes run without a waiting request.
internal sealed class ProviderHealth(TimeProvider clock, Func<double> jitter) {
  private const int TripThreshold = 3;
  private static readonly TimeSpan failureWindow = TimeSpan.FromSeconds(30);
  private static readonly TimeSpan rampInterval = TimeSpan.FromSeconds(10);
  private readonly Lock gate = new();
  private readonly Queue<long> recentFailures = new(TripThreshold);
  private readonly Dictionary<Guid, int> waitingByAgent = [];
  private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
  private ProviderHealthState state;
  private (ProviderFailure Reason, int? HttpStatus)? lastFailure;
  private DateTimeOffset? downSince, lastUsefulProgressAt;
  private (long Start, TimeSpan Delay, DateTimeOffset? At) retrySchedule;
  private int backoffSeconds = 1, inFlight, waitingCount, recoveryLimit;
  private bool probeInFlight, recoverySuccess;
  private long rampStarted;

  internal ProviderHealthSnapshot Read() {
    lock (gate) {
      long now = clock.GetTimestamp();
      AdvanceRamp(now);
      return new(state, downSince, lastUsefulProgressAt,
          state == ProviderHealthState.Down && !probeInFlight ? retrySchedule.At : null,
          downSince is null ? null : lastFailure?.Reason, downSince is null ? null : lastFailure?.HttpStatus,
          waitingCount, waitingByAgent.ToImmutableDictionary());
    }
  }

  // Check the known wait before the caller retracts a failed stream. Admission rechecks after retraction.
  internal void CheckRetry(ProviderRetryPolicy retry, bool immediateFallback) {
    lock (gate) {
      long now = clock.GetTimestamp();
      retry.RequireTimeFor(AdmissionDelay(now, isRetry: true, immediateFallback) ?? TimeSpan.Zero);
    }
  }

  internal async Task<Attempt> EnterAsync(Guid? agentId, ProviderRetryPolicy budget, bool isRetry,
      bool immediateFallback, Func<DateTimeOffset?, Task>? publishRetry, CancellationToken cancellationToken) {
    Attempt? attempt = null;
    bool queued = false;
    DateTimeOffset? published = null;
    try {
      while (attempt is null) {
        TimeSpan wait = TimeSpan.Zero;
        DateTimeOffset? retryAt = null;
        Task signal = Task.CompletedTask;
        long now;
        lock (gate) {
          cancellationToken.ThrowIfCancellationRequested();
          now = clock.GetTimestamp();
          AdvanceRamp(now);
          TimeSpan? delay = AdmissionDelay(now, isRetry, immediateFallback);
          if (delay == TimeSpan.Zero) {
            budget.RequireTimeFor(TimeSpan.Zero);
            attempt = new(this, state == ProviderHealthState.Down);
            probeInFlight |= attempt.IsProbe;
            inFlight++;
          } else {
            budget.StartWaiting(lastFailure?.Reason ?? ProviderFailure.ProviderUnavailable);
            TimeSpan? scheduledRetry = state == ProviderHealthState.Recovering ? null : delay;
            budget.RequireTimeFor(isRetry ? scheduledRetry.GetValueOrDefault() : TimeSpan.Zero);
            if (!queued) {
              ChangeWaitingCount(agentId, 1);
              queued = true;
            }
            wait = delay is { } timed && timed < budget.Remaining ? timed : budget.Remaining;
            if (scheduledRetry is not null)
              retryAt = retrySchedule.At;
            signal = changed.Task;
          }
          if (attempt is not null && queued) {
            ChangeWaitingCount(agentId, -1);
            queued = false;
          }
        }
        if (publishRetry is not null && retryAt != published) {
          published = retryAt;
          await publishRetry(retryAt);
        }
        if (attempt is null)
          await WaitForChangeAsync(signal, wait - clock.GetElapsedTime(now), cancellationToken);
      }
      return attempt;
    } catch {
      attempt?.Dispose();
      throw;
    } finally {
      if (queued) {
        lock (gate)
          ChangeWaitingCount(agentId, -1);
      }
      if (published is not null && publishRetry is not null)
        await publishRetry(null);
    }
  }

  private async Task WaitForChangeAsync(Task signal, TimeSpan wait, CancellationToken cancellationToken) {
    if (wait <= TimeSpan.Zero) return;
    try {
      // WaitAsync truncates to whole milliseconds. Round up so it cannot fire before the deadline.
      await signal.WaitAsync(TimeSpan.FromMilliseconds(Math.Ceiling(wait.TotalMilliseconds)), clock, cancellationToken);
    } catch (TimeoutException) {
      // A scheduled probe, ramp check or request deadline is now due. Recheck under the lock.
    }
  }

  // Null means a slot must finish (or the state must change) before another request can enter.
  private TimeSpan? AdmissionDelay(long now, bool isRetry, bool immediateFallback) => state switch {
    ProviderHealthState.Down => probeInFlight ? null : RetryDelay(now),
    ProviderHealthState.Recovering when inFlight >= recoveryLimit => recoverySuccess ? RampDelay(now) : null,
    ProviderHealthState.Healthy when isRetry && !immediateFallback => RetryDelay(now),
    _ => TimeSpan.Zero
  };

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

  private void ChangeWaitingCount(Guid? agentId, int delta) {
    waitingCount += delta;
    if (agentId is not { } id) return;
    int count = waitingByAgent.GetValueOrDefault(id) + delta;
    if (count == 0)
      waitingByAgent.Remove(id);
    else
      waitingByAgent[id] = count;
  }

  private void RecordProgress() {
    lock (gate)
      lastUsefulProgressAt = clock.GetUtcNow();
  }

  private void FinishAttempt(bool probe, bool succeeded, ProviderOperationException? failure) {
    lock (gate) {
      long now = clock.GetTimestamp();
      inFlight--;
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
        }
        if (state == ProviderHealthState.Recovering)
          recoverySuccess = true;
      }
      if (state != ProviderHealthState.Healthy)
        NotifyWaiters();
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
        NotifyWaiters();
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

  private void AdvanceRamp(long now) {
    if (state != ProviderHealthState.Recovering || !recoverySuccess || RampDelay(now) > TimeSpan.Zero) return;
    if (recoveryLimit < 8) {
      recoveryLimit *= 2;
      recoverySuccess = false;
      rampStarted = now;
    } else {
      state = ProviderHealthState.Healthy;
      downSince = null;
      lastFailure = null;
      backoffSeconds = 1;
      retrySchedule = default;
    }
    NotifyWaiters();
  }

  private void NotifyWaiters() {
    if (waitingCount == 0) return;
    changed.TrySetResult();
    changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
  }

  // Dispose without a result on caller cancellation, a permanent rejection or an abandoned stream.
  internal sealed class Attempt(ProviderHealth health, bool isProbe) : IDisposable {
    private bool finished;
    internal bool IsProbe { get; } = isProbe;

    internal void RecordProgress() => health.RecordProgress();

    internal void Succeed() => Finish(succeeded: true, null);
    internal void Fail(ProviderOperationException failure) => Finish(succeeded: false, failure);
    public void Dispose() => Finish(succeeded: false, null);

    private void Finish(bool succeeded, ProviderOperationException? failure) {
      if (finished) return;
      finished = true;
      health.FinishAttempt(IsProbe, succeeded, failure);
    }
  }
}
