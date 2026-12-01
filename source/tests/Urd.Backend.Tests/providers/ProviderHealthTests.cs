using Urd.Backend.Tests.Support;
using Urd.Core.Providers;
using Xunit;

namespace Urd.Backend.Tests.Providers;

public sealed class ProviderHealthTests {
  private static readonly TimeSpan timeout = TimeSpan.FromSeconds(5);
  private static readonly ProviderOperationException unavailable = Failure(503);

  [Fact]
  public async Task ThreeFailuresWithinRollingWindowTripEvenWithSuccessBetweenThem() {
    var clock = new ManualProviderClock();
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
    var clock = new ManualProviderClock();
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
    var expiring = Enter(health, clock);
    clock.Advance(TimeSpan.FromMinutes(5));
    await Assert.ThrowsAsync<ProviderOperationException>(() => expiring.WaitAsync(timeout));
    Assert.Equal(0, health.Read().WaitingCount);
    Assert.Null(health.Read().NextProbeAt);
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
    var clock = new ManualProviderClock();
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
  public async Task ACompletionAfterTheFinalRampDeadlineClassifiesTheSameWithOrWithoutPolling() {
    ProviderHealthSnapshot unobserved = await RunSequence(poll: false);
    ProviderHealthSnapshot observed = await RunSequence(poll: true);
    Assert.Equal(ProviderHealthState.Healthy, unobserved.State);
    Assert.Equal(unobserved, observed);

    static async Task<ProviderHealthSnapshot> RunSequence(bool poll) {
      var clock = new ManualProviderClock();
      var health = new ProviderHealth(clock, () => 1);
      (await Enter(health, clock)).Fail(Failure(429, retryAfter: TimeSpan.FromSeconds(1)));
      clock.Advance(TimeSpan.FromSeconds(1));
      (await Enter(health, clock)).Succeed();
      for (int stage = 0; stage < 3; stage++) {
        clock.Advance(TimeSpan.FromSeconds(10));
        (await Enter(health, clock)).Succeed();
      }
      using var finalAttempt = await Enter(health, clock);
      // A delayed timer callback must not leave the completion classified against the old ramp.
      clock.Advance(TimeSpan.FromSeconds(10), fireTimers: false);
      if (poll)
        Assert.Equal(ProviderHealthState.Recovering, health.Read().State);
      finalAttempt.Fail(unavailable);
      return health.Read();
    }
  }

  [Fact]
  public async Task RecoveryRequiresSuccessFromTheCurrentAdmissionStageEvenAfterTimeElapses() {
    var clock = new ManualProviderClock();
    var health = new ProviderHealth(clock, () => 1);
    using var old = await Enter(health, clock);
    (await Enter(health, clock)).Fail(Failure(429, retryAfter: TimeSpan.FromSeconds(1)));
    clock.Advance(TimeSpan.FromSeconds(1));
    (await Enter(health, clock)).Succeed();
    clock.Advance(TimeSpan.FromSeconds(10));

    using var currentStage = await Enter(health, clock).WaitAsync(timeout);
    old.Succeed();
    using var secondAtCurrentStage = await Enter(health, clock).WaitAsync(timeout);
    Task<ProviderHealth.Attempt> firstQueued = Enter(health, clock);
    Task<ProviderHealth.Attempt> secondQueued = Enter(health, clock);
    clock.Advance(TimeSpan.FromSeconds(30));
    Assert.False(firstQueued.IsCompleted);
    Assert.False(secondQueued.IsCompleted);
    Assert.Equal(2, health.Read().WaitingCount);

    currentStage.Succeed();
    using var firstAdmitted = await firstQueued.WaitAsync(timeout);
    using var secondAdmitted = await secondQueued.WaitAsync(timeout);
    Assert.Equal(ProviderHealthState.Recovering, health.Read().State);
    Assert.Equal(0, health.Read().WaitingCount);

    // An earlier recovery stage is stale too: completion frees one slot but cannot unlock stage 8.
    using var fourth = await Enter(health, clock).WaitAsync(timeout);
    Task<ProviderHealth.Attempt> refill = Enter(health, clock);
    Task<ProviderHealth.Attempt> stageEight = Enter(health, clock);
    secondAtCurrentStage.Succeed();
    using var refilled = await refill.WaitAsync(timeout);
    clock.Advance(TimeSpan.FromSeconds(30));
    Assert.Equal(1, health.Read().WaitingCount);
    firstAdmitted.Succeed();
    using var atEight = await stageEight.WaitAsync(timeout);
  }

  [Fact]
  public async Task PermanentAndQuotaFailuresDoNotAffectHealth() {
    var clock = new ManualProviderClock();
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
      health.EnterAsync(agent, new ProviderAdmissionBudget(clock), false, false, null, cancellation);
}
