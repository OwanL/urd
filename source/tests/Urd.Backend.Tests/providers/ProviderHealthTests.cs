using Urd.Core.Providers;
using Xunit;

namespace Urd.Backend.Tests.Providers;

public sealed class ProviderHealthTests {
  private static readonly TimeSpan timeout = TimeSpan.FromSeconds(5);
  private static readonly ProviderOperationException unavailable = Failure(503);

  [Fact]
  public async Task ThreeFailuresWithinRollingWindowTripEvenWithSuccessBetweenThem() {
    var clock = new ManualClock();
    var health = new ProviderHealth(clock, () => 1);
    (await Enter(health, clock)).Fail(unavailable);
    clock.Advance(TimeSpan.FromSeconds(29));
    (await Enter(health, clock)).Fail(unavailable);
    (await Enter(health, clock)).Succeed();
    clock.Advance(TimeSpan.FromSeconds(1));
    (await Enter(health, clock)).Fail(unavailable);
    Assert.Equal(ProviderHealthState.Healthy, health.Read().State); // First failure expired at 30 seconds.
    (await Enter(health, clock)).Fail(unavailable);
    var snapshot = health.Read();
    Assert.Equal(ProviderHealthState.Down, snapshot.State);
    Assert.Equal(ProviderFailure.ProviderUnavailable, snapshot.Reason);
    Assert.Equal(503, snapshot.HttpStatus);
    Assert.Equal(clock.GetUtcNow(), snapshot.DownSince);
  }

  [Fact]
  public async Task ProbeIsExclusiveAndBackoffUsesJitterCapAndRetryAfterMinimum() {
    var clock = new ManualClock();
    var health = new ProviderHealth(clock, () => 0); // Lower jitter bound: half the backoff.
    (await Enter(health, clock)).Fail(Failure(429, retryAfter: TimeSpan.FromSeconds(3)));
    Assert.Equal(clock.GetUtcNow().AddSeconds(3), health.Read().NextProbeAt);
    var pending = Enter(health, clock);
    Assert.False(pending.IsCompleted);
    clock.Advance(TimeSpan.FromSeconds(3));
    using var probe = await pending.WaitAsync(timeout);
    Assert.True(probe.IsProbe);
    Assert.Null(health.Read().NextProbeAt);

    using var cancellation = new CancellationTokenSource();
    var agent = Guid.NewGuid();
    var blocked = Enter(health, clock, agent, cancellation.Token);
    Assert.Equal(1, health.Read().WaitingByAgent[agent]);
    await cancellation.CancelAsync();
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocked.WaitAsync(timeout));
    Assert.Equal(0, health.Read().WaitingCount);
    Assert.Empty(health.Read().WaitingByAgent);
    probe.Fail(unavailable);

    foreach (double seconds in new[] { 1d, 2, 4, 8, 16, 30, 30 }) {
      Assert.Equal(clock.GetUtcNow().AddSeconds(seconds), health.Read().NextProbeAt);
      clock.Advance(TimeSpan.FromSeconds(seconds));
      using var next = await Enter(health, clock);
      Assert.True(next.IsProbe);
      next.Fail(unavailable);
    }
  }

  [Fact]
  public async Task RecoveryRampsOnlyAfterSuccessAndRelapseReturnsToDown() {
    var clock = new ManualClock();
    var health = new ProviderHealth(clock, () => 1);
    (await Enter(health, clock)).Fail(Failure(429, retryAfter: TimeSpan.FromSeconds(1)));
    clock.Advance(TimeSpan.FromSeconds(1));
    (await Enter(health, clock)).Succeed();
    Assert.Equal(ProviderHealthState.Recovering, health.Read().State);

    foreach (int limit in new[] { 1, 2, 4, 8 }) {
      var held = new List<ProviderHealth.Attempt>();
      for (int i = 0; i < limit; i++)
        held.Add(await Enter(health, clock).WaitAsync(timeout));
      var waiting = Enter(health, clock);
      Assert.False(waiting.IsCompleted);
      held[0].Succeed();
      using var replacement = await waiting.WaitAsync(timeout);
      var next = Enter(health, clock);
      Assert.False(next.IsCompleted);
      clock.Advance(TimeSpan.FromSeconds(10));
      using var admitted = await next.WaitAsync(timeout);
      foreach (var attempt in held) attempt.Dispose();
      Assert.Equal(limit == 8 ? ProviderHealthState.Healthy : ProviderHealthState.Recovering, health.Read().State);
    }
    Assert.Null(health.Read().DownSince);

    (await Enter(health, clock)).Fail(Failure(429, retryAfter: TimeSpan.FromSeconds(1)));
    clock.Advance(TimeSpan.FromSeconds(1));
    (await Enter(health, clock)).Succeed();
    (await Enter(health, clock)).Fail(unavailable);
    Assert.Equal(ProviderHealthState.Down, health.Read().State);
    Assert.Equal(clock.GetUtcNow().AddSeconds(2), health.Read().NextProbeAt);
  }

  [Fact]
  public async Task PermanentAndQuotaFailuresDoNotAffectHealth() {
    var clock = new ManualClock();
    var health = new ProviderHealth(clock, () => 1);
    for (int i = 0; i < 3; i++) {
      (await Enter(health, clock)).Fail(Failure(401));
      (await Enter(health, clock)).Fail(Failure(429, "insufficient_quota", TimeSpan.FromSeconds(60)));
    }
    var snapshot = health.Read();
    Assert.Equal(ProviderHealthState.Healthy, snapshot.State);
    Assert.Null(snapshot.DownSince);
    Assert.Null(snapshot.NextProbeAt);
    Assert.Null(snapshot.Reason);
  }

  private static ProviderOperationException Failure(int status, string? code = null, TimeSpan? retryAfter = null) =>
      ProviderOperationException.FromHttpError(status, null, code, null, null, retryAfter, null);

  private static Task<ProviderHealth.Attempt> Enter(ProviderHealth health, TimeProvider clock, Guid? agent = null,
      CancellationToken cancellation = default) =>
      health.EnterAsync(agent, new ProviderRetryPolicy(clock), false, false, null, cancellation);

  private sealed class ManualClock : TimeProvider {
    private readonly object gate = new();
    private readonly List<ManualTimer> timers = [];
    private long ticks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Interlocked.Read(ref ticks);
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(GetTimestamp());

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
      Assert.Equal(Timeout.InfiniteTimeSpan, period);
      lock (gate) {
        var timer = new ManualTimer(callback, state, GetTimestamp() + dueTime.Ticks);
        timers.Add(timer);
        return timer;
      }
    }

    internal void Advance(TimeSpan elapsed) {
      List<ManualTimer> due;
      lock (gate) {
        Interlocked.Add(ref ticks, elapsed.Ticks);
        due = timers.Where(timer => timer.Deadline <= ticks).ToList();
        timers.RemoveAll(timer => timer.Deadline <= ticks);
      }
      foreach (var timer in due) timer.Fire();
    }

    private sealed class ManualTimer(TimerCallback callback, object? state, long deadline) : ITimer {
      private TimerCallback? pending = callback;
      internal long Deadline { get; } = deadline;
      internal void Fire() => Interlocked.Exchange(ref pending, null)?.Invoke(state);
      public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
      public void Dispose() => Interlocked.Exchange(ref pending, null);
      public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
  }
}
