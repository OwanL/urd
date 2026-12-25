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
    int alerts = 0;
    var health = new ProviderHealth(clock, () => 1, () => alerts++);
    (await Enter(health)).Fail(unavailable);
    clock.Advance(TimeSpan.FromSeconds(29));
    (await Enter(health)).Fail(unavailable);
    (await Enter(health)).Succeed();
    clock.Advance(TimeSpan.FromSeconds(1));
    (await Enter(health)).Fail(unavailable);
    Assert.Equal(ProviderHealthState.Healthy, health.Read().State); // First failure expired at 30 seconds.
    Assert.Equal(0, alerts);
    (await Enter(health)).Fail(unavailable);
    Assert.Equal(1, alerts);
    var snapshot = health.Read();
    Assert.Equal(ProviderHealthState.Down, snapshot.State);
    Assert.Equal(ProviderFailure.ProviderUnavailable, snapshot.Reason);
    Assert.Equal(503, snapshot.HttpStatus);
    Assert.Equal(clock.GetUtcNow(), snapshot.DownSince);
  }

  [Fact]
  public async Task HttpsRetryIsVisibleOnlyDuringItsOwnAttempt() {
    int alerts = 0;
    var health = new ProviderHealth(new ManualProviderClock(), () => 1, () => alerts++);
    Guid agent = Guid.NewGuid();
    using var first = await Enter(health, agent);
    using var second = await Enter(health, agent);
    first.ReportRetry("Server error");
    second.ReportRetry("Connection lost");
    Assert.Equal(2, health.Read().Retries.Count);
    first.Succeed();
    Assert.Equal(new ProviderHealthRetry(agent, "Connection lost"), Assert.Single(health.Read().Retries));
    Assert.Equal(ProviderHealthState.Healthy, health.Read().State);
    Assert.Equal(0, health.Read().WaitingCount);
    health.Invalidate();
    Assert.Empty(health.Read().Retries);
    second.Dispose();
    Assert.Equal(4, alerts);
  }

  [Fact]
  public async Task SlowStreamsAreAttemptOwnedAndReleasedOnFinishOrDispose() {
    var clock = new ManualProviderClock();
    ProviderHealth? health = null;
    int alerts = 0;
    health = new ProviderHealth(clock, () => 1, () => {
      alerts++;
      Assert.True(Task.Run(() => health!.Read()).Wait(timeout));
    });
    Guid agent = Guid.NewGuid();
    using var first = await Enter(health, agent);
    using var second = await Enter(health, agent);
    DateTimeOffset firstPause = clock.GetUtcNow().AddMinutes(1);
    DateTimeOffset secondPause = firstPause.AddMinutes(1);

    first.SetSlowStream(firstPause);
    first.SetSlowStream(firstPause);
    second.SetSlowStream(secondPause);
    Assert.Equal(2, alerts);
    Assert.Equal(new[] { firstPause, secondPause }, health.Read().SlowStreams.Select(stream => stream.PauseAt).OrderBy(pauseAt => pauseAt).ToArray());
    Assert.All(health.Read().SlowStreams, stream => Assert.Equal(agent, stream.AgentId));
    Assert.Equal(ProviderHealthState.Healthy, health.Read().State);
    Assert.Equal(0, health.Read().WaitingCount);

    first.SetSlowStream(null);
    Assert.Equal(3, alerts);
    Assert.Equal(secondPause, Assert.Single(health.Read().SlowStreams).PauseAt);
    first.SetSlowStream(firstPause);
    Assert.Equal(4, alerts);
    first.Succeed();
    Assert.Equal(5, alerts);
    Assert.Equal(secondPause, Assert.Single(health.Read().SlowStreams).PauseAt);
    second.Dispose();
    Assert.Equal(6, alerts);
    Assert.Empty(health.Read().SlowStreams);
    Assert.Equal(ProviderHealthState.Healthy, health.Read().State);
  }

  [Fact]
  public async Task SlowStreamsIgnoreMissingAgentsAndInvalidatedAttempts() {
    var clock = new ManualProviderClock();
    int alerts = 0;
    var health = new ProviderHealth(clock, () => 1, () => alerts++);
    using var unowned = await Enter(health);
    unowned.SetSlowStream(clock.GetUtcNow());
    Assert.Empty(health.Read().SlowStreams);
    Assert.Equal(0, alerts);

    using var owned = await Enter(health, Guid.NewGuid());
    owned.SetSlowStream(clock.GetUtcNow());
    Assert.Single(health.Read().SlowStreams);
    Assert.Equal(1, alerts);
    health.Invalidate();
    Assert.Empty(health.Read().SlowStreams);
    Assert.Equal(2, alerts);
    owned.SetSlowStream(clock.GetUtcNow().AddMinutes(1));
    owned.SetSlowStream(null);
    Assert.Empty(health.Read().SlowStreams);
    Assert.Equal(2, alerts);
  }

  [Fact]
  public async Task ProbeIsExclusiveAndBackoffUsesJitterCapAndRetryAfterMinimum() {
    var clock = new ManualProviderClock();
    var health = new ProviderHealth(clock, () => 0); // Lower jitter bound: half the backoff.
    (await Enter(health)).Fail(Failure(429, retryAfter: TimeSpan.FromSeconds(3)));
    Assert.Equal(clock.GetUtcNow().AddSeconds(3), health.Read().NextProbeAt);
    var pending = Enter(health);
    Assert.False(pending.IsCompleted);
    clock.Advance(TimeSpan.FromSeconds(3));
    using var probe = await pending.WaitAsync(timeout);
    Assert.True(probe.IsProbe);
    Assert.Null(health.Read().NextProbeAt);

    using var cancellation = new CancellationTokenSource();
    var agent = Guid.NewGuid();
    var blocked = Enter(health, agent, cancellation.Token);
    Assert.Equal(1, health.Read().WaitingByAgent[agent]);
    await cancellation.CancelAsync();
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocked.WaitAsync(timeout));
    Assert.Equal(0, health.Read().WaitingCount);
    Assert.Empty(health.Read().WaitingByAgent);
    var expiring = Enter(health);
    clock.Advance(TimeSpan.FromMinutes(10));
    await Assert.ThrowsAsync<ProviderHealth.OutageException>(() => expiring.WaitAsync(timeout));
    Assert.Equal(0, health.Read().WaitingCount);
    Assert.Null(health.Read().NextProbeAt);
    probe.Fail(unavailable);

    foreach (double seconds in new[] { 1d, 2, 4, 8, 16, 30, 30 }) {
      Assert.Equal(clock.GetUtcNow().AddSeconds(seconds), health.Read().NextProbeAt);
      clock.Advance(TimeSpan.FromSeconds(seconds));
      using var next = await Enter(health);
      Assert.True(next.IsProbe);
      next.Fail(unavailable);
    }
  }

  [Fact]
  public async Task UsefulProgressMovesTheDeadlineForEveryWaiterOnOnlyThatConnection() {
    var clock = new ManualProviderClock();
    var first = new ProviderHealth(clock, () => 0);
    var other = new ProviderHealth(clock, () => 0);
    using var running = await Enter(first);
    ProviderOperationException throttle = Failure(429, retryAfter: TimeSpan.FromMinutes(30));
    (await Enter(first)).Fail(throttle);
    (await Enter(other)).Fail(throttle);
    Task<ProviderHealth.Attempt> firstWaiter = Enter(first);
    Task<ProviderHealth.Attempt> secondWaiter = Enter(first);
    Task<ProviderHealth.Attempt> otherWaiter = Enter(other);

    clock.Advance(TimeSpan.FromMinutes(9));
    running.RecordProgress();
    clock.MoveWallTime(TimeSpan.FromHours(6));
    clock.Advance(TimeSpan.FromMinutes(1));
    await Assert.ThrowsAsync<ProviderHealth.OutageException>(() => otherWaiter.WaitAsync(timeout));
    Assert.Equal(2, first.Read().WaitingCount);
    Assert.False(firstWaiter.IsCompleted);
    Assert.False(secondWaiter.IsCompleted);

    clock.Advance(TimeSpan.FromMinutes(9));
    await Assert.ThrowsAsync<ProviderHealth.OutageException>(() => firstWaiter.WaitAsync(timeout));
    await Assert.ThrowsAsync<ProviderHealth.OutageException>(() => secondWaiter.WaitAsync(timeout));
    Assert.Equal(0, first.Read().WaitingCount);
    running.Succeed(); // The outage deadline does not cancel work that was already admitted.
    clock.Advance(TimeSpan.FromMinutes(11));
    Assert.True(first.Read().ProbeEligible);
    Assert.Null(first.Read().NextProbeAt);
    using var probe = await Enter(first).WaitAsync(timeout);
    Assert.True(probe.IsProbe);
    Assert.False(first.Read().ProbeEligible);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task HealthySuccessExtendsTheDeadlineForARetryStillInCooldown(bool queuedAtSuccess) {
    var clock = new ManualProviderClock();
    int alerts = 0;
    var health = new ProviderHealth(clock, () => 1, () => alerts++);
    using var concurrent = await Enter(health);
    (await Enter(health)).Fail(Failure(503, retryAfter: TimeSpan.FromMinutes(30)));
    Task<ProviderHealth.Attempt>? retry = queuedAtSuccess ? QueueRetry() : null;

    clock.Advance(TimeSpan.FromMinutes(1));
    concurrent.Succeed();
    retry ??= QueueRetry();
    Assert.Equal(1, alerts);
    Assert.Equal(ProviderHealthState.Healthy, health.Read().State);
    Assert.Equal(1, health.Read().WaitingCount);

    clock.Advance(TimeSpan.FromMinutes(9)); // Original failure deadline; useful progress renewed it.
    Assert.False(retry.IsCompleted);
    clock.Advance(TimeSpan.FromMinutes(1));
    var outage = await Assert.ThrowsAsync<ProviderHealth.OutageException>(() => retry.WaitAsync(timeout));
    Assert.Equal(ProviderFailure.ProviderUnavailable, outage.Reason);
    Assert.Equal(0, health.Read().WaitingCount);

    Task<ProviderHealth.Attempt> QueueRetry() => health.EnterAsync(null, 2, false, null, default);
  }

  [Fact]
  public async Task AHealthReadCannotExpireWaitersEvenWhenTheDeadlineHasPassed() {
    var clock = new ManualProviderClock();
    var health = new ProviderHealth(clock, () => 1);
    (await Enter(health)).Fail(Failure(429, retryAfter: TimeSpan.FromMinutes(30)));
    Task<ProviderHealth.Attempt> waiting = Enter(health);
    clock.Advance(TimeSpan.FromMinutes(10), fireTimers: false);

    Assert.Equal(1, health.Read().WaitingCount);
    Assert.False(waiting.IsCompleted);

    clock.Advance(TimeSpan.Zero);
    await Assert.ThrowsAsync<ProviderHealth.OutageException>(() => waiting.WaitAsync(timeout));
    Assert.Equal(0, health.Read().WaitingCount);
  }

  [Fact]
  public async Task TheFirstFailureAfterHoursOfIdleTimeStartsAFullWindow() {
    var clock = new ManualProviderClock();
    var health = new ProviderHealth(clock, () => 1);
    (await Enter(health)).Succeed();
    clock.Advance(TimeSpan.FromHours(6));
    (await Enter(health)).Fail(Failure(429, retryAfter: TimeSpan.FromMinutes(30)));
    Task<ProviderHealth.Attempt> waiting = Enter(health);
    Assert.Equal(TimeSpan.FromMinutes(10), await clock.NextDelayAsync());
    clock.Advance(TimeSpan.FromMinutes(9));
    Assert.False(waiting.IsCompleted);
    clock.Advance(TimeSpan.FromMinutes(1));
    await Assert.ThrowsAsync<ProviderHealth.OutageException>(() => waiting.WaitAsync(timeout));
  }

  [Fact]
  public async Task FreshProbeAfterAnExhaustedIdleOutageGetsANewFailureStreak() {
    var clock = new ManualProviderClock();
    var health = new ProviderHealth(clock, () => 1);
    var throttle = Failure(429, retryAfter: TimeSpan.FromMinutes(30));
    (await Enter(health)).Fail(throttle);
    Task<ProviderHealth.Attempt> oldWaiter = Enter(health);
    clock.Advance(TimeSpan.FromHours(6));
    await Assert.ThrowsAsync<ProviderHealth.OutageException>(() => oldWaiter.WaitAsync(timeout));

    using var probe = await Enter(health).WaitAsync(timeout);
    Assert.True(probe.IsProbe);
    probe.Fail(throttle);
    Task<ProviderHealth.Attempt> waiting = health.EnterAsync(null, 2, false, null, default);
    Assert.Equal(TimeSpan.FromMinutes(10), await clock.NextDelayAsync());
    clock.Advance(TimeSpan.FromMinutes(10));
    await Assert.ThrowsAsync<ProviderHealth.OutageException>(() => waiting.WaitAsync(timeout));
  }

  [Fact]
  public async Task RecoveryRampsOnlyAfterSuccessAndRelapseReturnsToDown() {
    var clock = new ManualProviderClock();
    var health = new ProviderHealth(clock, () => 1);
    (await Enter(health)).Fail(Failure(429, retryAfter: TimeSpan.FromSeconds(1)));
    Assert.True(health.IsDown());
    clock.MoveWallTime(TimeSpan.FromHours(1));
    clock.Advance(TimeSpan.FromSeconds(1));
    Assert.Equal(TimeSpan.FromSeconds(1), health.Read().ContinuousDownTime);
    (await Enter(health)).Succeed();
    Assert.Equal(ProviderHealthState.Recovering, health.Read().State);
    Assert.Equal(TimeSpan.Zero, health.Read().ContinuousDownTime);
    Assert.False(health.IsDown());

    foreach (int limit in new[] { 1, 2, 4, 8 }) {
      var held = new List<ProviderHealth.Attempt>();
      for (int i = 0; i < limit; i++)
        held.Add(await Enter(health).WaitAsync(timeout));
      var waiting = Enter(health);
      Assert.False(waiting.IsCompleted);
      held[0].Succeed();
      using var replacement = await waiting.WaitAsync(timeout);
      var next = Enter(health);
      Assert.False(next.IsCompleted);
      clock.Advance(TimeSpan.FromSeconds(10));
      using var admitted = await next.WaitAsync(timeout);
      foreach (var attempt in held) attempt.Dispose();
      Assert.Equal(limit == 8 ? ProviderHealthState.Healthy : ProviderHealthState.Recovering, health.Read().State);
    }
    Assert.Null(health.Read().DownSince);

    (await Enter(health)).Fail(Failure(429, retryAfter: TimeSpan.FromSeconds(1)));
    clock.Advance(TimeSpan.FromSeconds(1));
    (await Enter(health)).Succeed();
    (await Enter(health)).Fail(unavailable);
    Assert.Equal(ProviderHealthState.Down, health.Read().State);
    Assert.Equal(TimeSpan.Zero, health.Read().ContinuousDownTime);
    Assert.Equal(clock.GetUtcNow(), health.Read().DownSince);
    Assert.Equal(clock.GetUtcNow().AddSeconds(2), health.Read().NextProbeAt);
  }

  [Fact]
  public async Task LateFinalRampWakeExpiresWaitersBeforeClearingTheStreak() {
    var clock = new ManualProviderClock();
    var health = new ProviderHealth(clock, () => 1);
    (await Enter(health)).Fail(Failure(429, retryAfter: TimeSpan.FromSeconds(1)));
    clock.Advance(TimeSpan.FromSeconds(1));
    (await Enter(health)).Succeed();
    for (int stage = 0; stage < 3; stage++) {
      clock.Advance(TimeSpan.FromSeconds(10));
      (await Enter(health)).Succeed();
    }

    var admitted = new List<ProviderHealth.Attempt>();
    try {
      for (int slot = 0; slot < 8; slot++)
        admitted.Add(await Enter(health).WaitAsync(timeout));
      Task<ProviderHealth.Attempt> retry = health.EnterAsync(null, 2, false, null, default);
      Assert.Equal(1, health.Read().WaitingCount);
      clock.Advance(TimeSpan.FromMinutes(10), fireTimers: false);
      clock.Advance(TimeSpan.Zero);
      await Assert.ThrowsAsync<ProviderHealth.OutageException>(() => retry.WaitAsync(timeout));
      Assert.Equal(ProviderHealthState.Healthy, health.Read().State);
    } finally {
      foreach (var attempt in admitted)
        attempt.Dispose();
    }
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
      (await Enter(health)).Fail(Failure(429, retryAfter: TimeSpan.FromSeconds(1)));
      clock.Advance(TimeSpan.FromSeconds(1));
      (await Enter(health)).Succeed();
      for (int stage = 0; stage < 3; stage++) {
        clock.Advance(TimeSpan.FromSeconds(10));
        (await Enter(health)).Succeed();
      }
      using var finalAttempt = await Enter(health);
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
    using var old = await Enter(health);
    (await Enter(health)).Fail(Failure(429, retryAfter: TimeSpan.FromSeconds(1)));
    clock.Advance(TimeSpan.FromSeconds(1));
    (await Enter(health)).Succeed();
    clock.Advance(TimeSpan.FromSeconds(10));

    using var currentStage = await Enter(health).WaitAsync(timeout);
    old.Succeed();
    using var secondAtCurrentStage = await Enter(health).WaitAsync(timeout);
    Task<ProviderHealth.Attempt> firstQueued = Enter(health);
    Task<ProviderHealth.Attempt> secondQueued = Enter(health);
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
    using var fourth = await Enter(health).WaitAsync(timeout);
    Task<ProviderHealth.Attempt> refill = Enter(health);
    Task<ProviderHealth.Attempt> stageEight = Enter(health);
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
      (await Enter(health)).Fail(Failure(401));
      (await Enter(health)).Fail(Failure(429, "insufficient_quota", TimeSpan.FromSeconds(60)));
    }
    var snapshot = health.Read();
    Assert.Equal(ProviderHealthState.Healthy, snapshot.State);
    Assert.Null(snapshot.DownSince);
    Assert.Null(snapshot.NextProbeAt);
    Assert.Null(snapshot.Reason);
  }

  [Fact]
  public async Task WaitObserverTracksActualBlockerUntilAdmission() {
    var clock = new ManualProviderClock();
    var health = new ProviderHealth(clock, () => 1);
    using var earlier = await Enter(health);
    (await Enter(health)).Fail(Failure(429, retryAfter: TimeSpan.FromSeconds(1)));
    var events = new List<(ProviderWaitReason? Reason, DateTimeOffset? RetryAt)>();
    Task<ProviderHealth.Attempt> probe = Enter(health);
    Task<ProviderHealth.Attempt> waiting = health.EnterAsync(null, null, false, null, default,
        (reason, retryAt) => events.Add((reason, retryAt)));
    Assert.Equal((ProviderWaitReason.RetryDelay, clock.GetUtcNow().AddSeconds(1)), Assert.Single(events));

    clock.Advance(TimeSpan.FromSeconds(1));
    using var admittedProbe = await probe.WaitAsync(timeout);
    Assert.Equal((ProviderWaitReason.ProbeInFlight, null), events[1]);
    admittedProbe.Succeed();
    Assert.Equal((ProviderWaitReason.RecoveryCapacity, null), events[2]);
    earlier.Dispose();
    using var admitted = await waiting.WaitAsync(timeout);
    Assert.Equal((null, null), events[3]);
    Assert.Equal(4, events.Count);
  }

  [Fact]
  public async Task WaitObserverClearsOnCancellationInvalidationAndExpiry() {
    foreach (string ending in new[] { "cancel", "invalidate", "expire" }) {
      var clock = new ManualProviderClock();
      var health = new ProviderHealth(clock, () => 1);
      (await Enter(health)).Fail(Failure(429, retryAfter: TimeSpan.FromMinutes(30)));
      using var cancellation = new CancellationTokenSource();
      var events = new List<ProviderWaitReason?>();
      Task<ProviderHealth.Attempt> waiting = health.EnterAsync(null, null, false, null, cancellation.Token,
          (reason, _) => events.Add(reason));
      if (ending == "cancel") {
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(timeout));
      } else if (ending == "invalidate") {
        health.Invalidate();
        await Assert.ThrowsAsync<ProviderHealth.InvalidatedException>(() => waiting.WaitAsync(timeout));
      } else {
        clock.Advance(TimeSpan.FromMinutes(10));
        await Assert.ThrowsAsync<ProviderHealth.OutageException>(() => waiting.WaitAsync(timeout));
      }
      Assert.Equal([ProviderWaitReason.RetryDelay, null], events);
    }
  }

  [Fact]
  public async Task HealthyRetryCooldownIsObservedButImmediateAdmissionIsNot() {
    var clock = new ManualProviderClock();
    var health = new ProviderHealth(clock, () => 1);
    var events = new List<ProviderWaitReason?>();
    (await health.EnterAsync(null, null, false, null, default, (reason, _) => events.Add(reason))).Fail(unavailable);
    Assert.Empty(events);
    Task<ProviderHealth.Attempt> retry = health.EnterAsync(null, 2, false, null, default, (reason, _) => events.Add(reason));
    Assert.Equal([ProviderWaitReason.RetryDelay], events);
    clock.Advance(TimeSpan.FromSeconds(1));
    using var admitted = await retry.WaitAsync(timeout);
    Assert.Equal([ProviderWaitReason.RetryDelay, null], events);
  }

  private static ProviderOperationException Failure(int status, string? code = null, TimeSpan? retryAfter = null) =>
      ProviderOperationException.FromHttpError(status, null, code, null, null, retryAfter, null);

  private static Task<ProviderHealth.Attempt> Enter(ProviderHealth health, Guid? agent = null,
      CancellationToken cancellation = default) =>
      health.EnterAsync(agent, null, false, null, cancellation);
}
