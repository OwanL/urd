using Urd.Backend.Tests.Support;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

public sealed class WebSearchCooldownTests {
  private readonly ManualProviderClock clock = new();
  private readonly WebSearchCooldown cooldown;
  private static readonly WebSearchSourceResult limited = new(WebSearchStatus.RateLimited, []);
  private static readonly WebSearchSourceResult success = new(WebSearchStatus.Completed, []);

  public WebSearchCooldownTests() {
    cooldown = new WebSearchCooldown(clock);
  }

  private Task<WebSearchSourceResult> Run(WebSearchSourceResult result) =>
      cooldown.SearchAsync((_, _) => Task.FromResult(result), "query", default);

  [Fact]
  public async Task EscalatesOnlyOnNewAttemptsAndResetsAfterSuccess() {
    foreach (int minutes in new[] { 1, 5, 15, 60, 60 }) {
      Assert.Equal(WebSearchStatus.RateLimited, (await Run(limited)).Status);
      clock.Advance(TimeSpan.FromMinutes(minutes) - TimeSpan.FromSeconds(1));
      Assert.Equal(WebSearchStatus.RateLimited, (await Run(success)).Status);
      clock.Advance(TimeSpan.FromSeconds(1));
    }
    Assert.Equal(success, await Run(success));
    await Run(limited);
    clock.Advance(TimeSpan.FromMinutes(1));
    Assert.Equal(success, await Run(success));
  }

  [Fact]
  public async Task FailedRecoveryChecksPauseForOneMinuteWithoutEscalatingTheLimit() {
    await Run(limited);
    clock.Advance(TimeSpan.FromMinutes(1));
    foreach (var status in new[] { WebSearchStatus.TimedOut, WebSearchStatus.Blocked, WebSearchStatus.Failed }) {
      var failure = new WebSearchSourceResult(status, [], "cause");
      Assert.Equal(failure, await Run(failure));
      clock.Advance(TimeSpan.FromSeconds(59));
      Assert.Equal(WebSearchStatus.RateLimited, (await Run(success)).Status);
      clock.Advance(TimeSpan.FromSeconds(1));
    }
    await Run(limited);
    clock.Advance(TimeSpan.FromMinutes(4));
    Assert.Equal(WebSearchStatus.RateLimited, (await Run(success)).Status);
    clock.Advance(TimeSpan.FromMinutes(1));
    Assert.Equal(success, await Run(success));
  }

  [Fact]
  public async Task FailedCheckDoesNotShortenALateRetryAfter() {
    TaskCompletionSource<WebSearchSourceResult> late = new(TaskCreationOptions.RunContinuationsAsynchronously);
    var earlier = cooldown.SearchAsync((_, _) => late.Task, "first", default);
    await Run(limited with { RetryAfter = TimeSpan.FromSeconds(1) });
    clock.Advance(TimeSpan.FromSeconds(1));
    TaskCompletionSource<WebSearchSourceResult> probe = new(TaskCreationOptions.RunContinuationsAsynchronously);
    var checking = cooldown.SearchAsync((_, _) => probe.Task, "probe", default);
    late.SetResult(limited with { RetryAfter = TimeSpan.FromMinutes(3) });
    await earlier;
    probe.SetResult(new WebSearchSourceResult(WebSearchStatus.TimedOut, []));
    await checking;
    clock.Advance(TimeSpan.FromMinutes(1));
    Assert.Equal(WebSearchStatus.RateLimited, (await Run(success)).Status);
    clock.Advance(TimeSpan.FromMinutes(2));
    Assert.Equal(success, await Run(success));
  }

  [Fact]
  public async Task ConcurrentLimitsShareOneStepAndRespectTheLongestRetryAfter() {
    TaskCompletionSource<WebSearchSourceResult> pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
    var earlier = cooldown.SearchAsync((_, _) => pending.Task, "first", default);
    await Run(limited);
    pending.SetResult(limited with { RetryAfter = TimeSpan.FromMinutes(2) });
    await earlier;
    clock.Advance(TimeSpan.FromMinutes(1));
    Assert.Equal(WebSearchStatus.RateLimited, (await Run(success)).Status);
    clock.Advance(TimeSpan.FromMinutes(1));
    await Run(limited);
    clock.Advance(TimeSpan.FromMinutes(5));
    Assert.Equal(success, await Run(success));
  }

  [Fact]
  public async Task LateSuccessDoesNotClearCooldownAndOnlyOneSearchChecksRecovery() {
    TaskCompletionSource<WebSearchSourceResult> late = new(TaskCreationOptions.RunContinuationsAsynchronously);
    var earlier = cooldown.SearchAsync((_, _) => late.Task, "first", default);
    await Run(limited);
    late.SetResult(success);
    Assert.Equal(success, await earlier);
    await AssertSkipped();
    clock.Advance(TimeSpan.FromMinutes(1));
    using var stop = new CancellationTokenSource();
    TaskCompletionSource<WebSearchSourceResult> probe = new(TaskCreationOptions.RunContinuationsAsynchronously);
    var pending = cooldown.SearchAsync((_, token) => probe.Task.WaitAsync(token), "probe", stop.Token);
    await AssertSkipped();
    await stop.CancelAsync();
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    Assert.Equal(success, await Run(success));

    async Task AssertSkipped() {
      var skipped = await cooldown.SearchAsync((_, _) => throw new InvalidOperationException("Unexpected You.com call"), "other", default);
      Assert.Equal(WebSearchStatus.RateLimited, skipped.Status);
      Assert.Contains("skipped", skipped.Message);
    }
  }
}
