using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class LogWindowTests {
  private static readonly DateTimeOffset now = new(2026, 12, 20, 9, 0, 0, TimeSpan.FromHours(13));
  private static readonly DateTimeOffset lifetimeStart = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

  [Fact]
  public void DefaultsToNoStartAndCurrentEndInUtc() {
    LogWindow window = LogWindow.Parse(null, null, now, null, lifetimeStart);

    Assert.Null(window.Since);
    Assert.Equal(now.ToUniversalTime(), window.Until);
    Assert.Equal(TimeSpan.Zero, window.Until.Offset);
  }

  [Theory]
  [InlineData("1s", 1)]
  [InlineData("2m", 120)]
  [InlineData("3h", 10800)]
  [InlineData("4d", 345600)]
  [InlineData("2w", 1209600)]
  public void ParsesPositiveDurationsRelativeToUntil(string since, int seconds) {
    DateTimeOffset until = new(2026, 12, 20, 12, 0, 0, TimeSpan.FromHours(12));

    LogWindow window = LogWindow.Parse(since, null, until, null, lifetimeStart);

    Assert.Equal(until.ToUniversalTime().AddSeconds(-seconds), window.Since);
    Assert.Equal(until.ToUniversalTime(), window.Until);
  }

  [Fact]
  public void ParsesBuildAndLifetimeStarts() {
    DateTimeOffset build = new(2026, 12, 19, 6, 0, 0, TimeSpan.FromHours(13));

    LogWindow buildWindow = LogWindow.Parse("build", null, now, build, lifetimeStart);
    LogWindow lifetimeWindow = LogWindow.Parse("lifetime", null, now, build, lifetimeStart);

    Assert.Equal(build.ToUniversalTime(), buildWindow.Since);
    Assert.Equal(lifetimeStart, lifetimeWindow.Since);
  }

  [Fact]
  public void ParsesOffsetTimestampWithOptionalSecondsAndFractionalSeconds() {
    LogWindow withSeconds = LogWindow.Parse("2026-12-20T08:12:13.125+13:00", null, now, null, lifetimeStart);
    LogWindow withoutSeconds = LogWindow.Parse(null, "2026-12-20T09:12Z", now, null, lifetimeStart);

    Assert.Equal(new DateTimeOffset(2026, 12, 19, 19, 12, 13, 125, TimeSpan.Zero), withSeconds.Since);
    Assert.Equal(new DateTimeOffset(2026, 12, 20, 9, 12, 0, TimeSpan.Zero), withoutSeconds.Until);
  }

  [Theory]
  [InlineData("")]
  [InlineData("0s")]
  [InlineData("-1m")]
  [InlineData("1.5h")]
  [InlineData("9223372036854775807w")]
  [InlineData("999999999999999999999w")]
  public void RejectsInvalidOrOverflowingDurations(string since) {
    Assert.Throws<CliException>(() => LogWindow.Parse(since, null, now, null, lifetimeStart));
  }

  [Fact]
  public void RejectsTimestampWithoutExplicitOffsetAndMalformedTimestamp() {
    foreach (string value in new[] { "2026-12-20T09:12:13", "2026-02-30T09:12Z", "2026-12-20 09:12Z" })
      Assert.Throws<CliException>(() => LogWindow.Parse(value, null, now, null, lifetimeStart));
    Assert.Throws<CliException>(() => LogWindow.Parse(null, "2026-12-20T09:12:13", now, null, lifetimeStart));
  }

  [Fact]
  public void RejectsMissingBuildTimestampAndNonPositiveWindows() {
    Assert.Throws<CliException>(() => LogWindow.Parse("build", null, now, null, lifetimeStart));
    Assert.Throws<CliException>(() => LogWindow.Parse("2026-12-20T09:00+13:00", "2026-12-20T08:00+13:00", now, null, lifetimeStart));
    Assert.Throws<CliException>(() => LogWindow.Parse("1d", "0001-01-01T00:00Z", now, null, lifetimeStart));
    Assert.Throws<CliException>(() => LogWindow.Parse("2026-12-20T09:00+13:00", null, now, null, lifetimeStart));
  }
}
