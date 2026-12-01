namespace Urd.Core.Providers;

// Bounds one logical request's admissions; the provider health tracker schedules retries.
internal sealed class ProviderAdmissionBudget(TimeProvider clock) {
  internal const string RateLimitStatusProperty = "urd.rate_limit_retry_status";
  private static readonly TimeSpan retryWindow = TimeSpan.FromMinutes(5);
  private long? startedAt;
  private ProviderOperationException? lastFailure;

  internal TimeSpan Remaining => RemainingAt(clock.GetTimestamp());
  internal (long Start, TimeSpan Delay) Deadline => (startedAt!.Value, retryWindow);

  internal TimeSpan RemainingAt(long now) =>
      startedAt is { } start ? retryWindow - clock.GetElapsedTime(start, now) : retryWindow;

  internal void RecordFailure(ProviderOperationException failure) {
    startedAt ??= clock.GetTimestamp();
    lastFailure = failure;
  }

  internal void StartWaiting(ProviderFailure reason) {
    if (startedAt is not null) return;
    RecordFailure(new(reason, "The provider did not become available within the five-minute retry window."));
  }

  internal void RequireTimeFor(TimeSpan delay) {
    if (delay < Remaining || lastFailure is not { } failure) return;
    if (failure.Failure == ProviderFailure.RateLimited)
      throw new ProviderOperationException(ProviderFailure.RateLimited,
          "Urd stopped retrying because another attempt would exceed the five-minute retry window.");
    throw failure;
  }
}
