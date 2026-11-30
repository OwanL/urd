namespace Urd.Core.Providers;

// One logical inference request's retry budget, measured with a monotonic clock.
internal sealed class ProviderRetryPolicy(TimeProvider clock) {
  internal const string RateLimitStatusProperty = "urd.rate_limit_retry_status";
  private static readonly TimeSpan retryWindow = TimeSpan.FromMinutes(5);
  private readonly long startedAt = clock.GetTimestamp();
  private int backoffSeconds = 1;
  private ProviderOperationException? lastFailure;

  private TimeSpan Remaining => retryWindow - clock.GetElapsedTime(startedAt);

  internal void CheckDeadline() => RequireTimeFor(TimeSpan.Zero);

  internal TimeSpan PlanRetry(ProviderOperationException failure) {
    if (failure.FailureKind != ProviderFailureKind.Transient)
      throw failure;
    lastFailure = failure;
    TimeSpan delay = TimeSpan.FromSeconds(backoffSeconds * (0.5 + Random.Shared.NextDouble() * 0.5));
    backoffSeconds = Math.Min(backoffSeconds * 2, 15);
    if (failure.RetryAfter > delay)
      delay = failure.RetryAfter.Value;
    RequireTimeFor(delay);
    return delay;
  }

  internal async Task WaitAsync(TimeSpan delay, Func<DateTimeOffset?, Task>? publish,
      CancellationToken cancellation) {
    cancellation.ThrowIfCancellationRequested();
    RequireTimeFor(delay);
    long waitingSince = clock.GetTimestamp();
    try {
      if (publish is not null)
        await publish(clock.GetUtcNow() + delay);
      TimeSpan waitingLeft = delay - clock.GetElapsedTime(waitingSince);
      if (waitingLeft > TimeSpan.Zero)
        await Task.Delay(waitingLeft, clock, cancellation);
    } finally {
      if (publish is not null)
        await publish(null);
    }
    cancellation.ThrowIfCancellationRequested();
    CheckDeadline();
  }

  private void RequireTimeFor(TimeSpan delay) {
    if (delay < Remaining || lastFailure is not { } failure) return;
    if (failure.Failure == ProviderFailure.RateLimited)
      throw new ProviderOperationException(ProviderFailure.RateLimited,
          "Urd stopped retrying because another attempt would exceed the five-minute retry window.");
    throw failure;
  }
}
