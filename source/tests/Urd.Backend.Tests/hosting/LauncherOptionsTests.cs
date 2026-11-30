using Urd.Launcher;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class LauncherOptionsTests {
  [Fact]
  public void DefaultsToThePerUserProfile() {
    string local = Path.Combine(Path.GetTempPath(), "urd-local");

    var options = LauncherOptions.Parse([], local);

    Assert.Equal(Path.Combine(local, "Urd", "profile"), options.DataRoot);
    Assert.False(options.NoOpen);
    Assert.False(options.NoTray);
    Assert.False(options.Staged);
  }

  [Fact]
  public void ExplicitDataRootSupportsIsolatedProfiles() {
    string local = Path.Combine(Path.GetTempPath(), "urd-local");
    string profile = Path.Combine(Path.GetTempPath(), "urd-test-" + Guid.NewGuid().ToString("N"));

    var options = LauncherOptions.Parse(
        ["--no-tray", "--data-root", profile, "--staged", "--no-open"], local);

    Assert.Equal(Path.GetFullPath(profile), options.DataRoot);
    Assert.True(options.NoOpen);
    Assert.True(options.NoTray);
    Assert.True(options.Staged);
    Assert.Equal(Path.GetFullPath(profile), LauncherOptions.Parse(["--data-root", profile], "").DataRoot);
  }

  [Fact]
  public void RejectsInvalidOrAmbiguousArguments() {
    string local = Path.Combine(Path.GetTempPath(), "urd-local");
    string profile = Path.Combine(Path.GetTempPath(), "urd-test");

    Assert.Throws<ArgumentException>(() => LauncherOptions.Parse(["--unknown"], local));
    Assert.Throws<ArgumentException>(() => LauncherOptions.Parse(["--no-open", "--no-open"], local));
    Assert.Throws<ArgumentException>(() => LauncherOptions.Parse(
        ["--data-root", profile, "--data-root", profile], local));
    Assert.Throws<ArgumentException>(() => LauncherOptions.Parse(["--data-root"], local));
    Assert.Throws<ArgumentException>(() => LauncherOptions.Parse(["--data-root", "relative"], local));
    Assert.Throws<ArgumentException>(() => LauncherOptions.Parse(["--data-root", " "], local));
    Assert.Throws<InvalidOperationException>(() => LauncherOptions.Parse([], ""));
  }
}
