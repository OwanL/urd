using System.Collections.Concurrent;
using Urd.Core.Providers;
using Xunit;

namespace Urd.Backend.Tests.Providers;

public sealed class ProviderRetryPolicyTests {
  [Fact]
  public async Task RetryAfterIsMinimumAndStatusIsCleared() {
    var clock = new ImmediateClock();
    var policy = new ProviderRetryPolicy(clock);
    var statuses = new List<DateTimeOffset?>();
    var failure = ProviderOperationException.FromHttpError(429, null, null, null, null, TimeSpan.FromSeconds(60), null);

    await policy.WaitAsync(policy.PlanRetry(failure), value => { statuses.Add(value); return Task.CompletedTask; },
        CancellationToken.None);

    Assert.Equal(TimeSpan.FromSeconds(60), Assert.Single(clock.Delays));
    Assert.Equal(clock.GetUtcNow() + TimeSpan.FromSeconds(60), statuses[0]);
    Assert.Null(statuses[1]);
  }

  [Fact]
  public void RetryAfterBeyondWindowReturnsOriginalFailureWithoutWaiting() {
    var clock = new ImmediateClock();
    var policy = new ProviderRetryPolicy(clock);
    var failure = ProviderOperationException.FromHttpError(503, null, null, null, null, TimeSpan.FromMinutes(5), null);

    Assert.Same(failure, Assert.Throws<ProviderOperationException>(() => policy.PlanRetry(failure)));
    Assert.Empty(clock.Delays);
  }

  [Fact]
  public async Task CancellationDuringWaitClearsStatus() {
    using var cancellation = new CancellationTokenSource();
    var statuses = new List<DateTimeOffset?>();
    var failure = ProviderOperationException.FromHttpError(429, null, null, null, null, null, null);
    var policy = new ProviderRetryPolicy(TimeProvider.System);

    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => policy.WaitAsync(policy.PlanRetry(failure), value => {
      statuses.Add(value);
      if (value is not null) cancellation.Cancel();
      return Task.CompletedTask;
    }, cancellation.Token));
    Assert.NotNull(statuses[0]);
    Assert.Null(statuses[1]);
  }

  [Fact]
  public async Task BackoffGrowsWithJitter() {
    var clock = new ImmediateClock();
    var policy = new ProviderRetryPolicy(clock);
    var failure = ProviderOperationException.FromHttpError(503, null, null, null, null, null, null);

    for (int i = 0; i < 3; i++)
      await policy.WaitAsync(policy.PlanRetry(failure), null, CancellationToken.None);

    TimeSpan[] delays = clock.Delays.ToArray();
    Assert.InRange(delays[0], TimeSpan.FromSeconds(.5), TimeSpan.FromSeconds(1));
    Assert.InRange(delays[1], TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));
    Assert.InRange(delays[2], TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4));
  }

  private sealed class ImmediateClock : TimeProvider {
    internal ConcurrentQueue<TimeSpan> Delays { get; } = new();
    public override long GetTimestamp() => 0;
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
      Delays.Enqueue(dueTime);
      return base.CreateTimer(callback, state, TimeSpan.Zero, period);
    }
  }
}
