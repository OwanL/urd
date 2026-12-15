using Urd.Launcher;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class LauncherOptionsTests {
  [Fact]
  public void DefaultsToThePerUserProfile() {
    string local = Path.Combine(Path.GetTempPath(), "urd-local");

    var options = LauncherOptions.Parse([], local);

    Assert.Equal(Path.Combine(local, "Urd", "profile"), options.DataRoot);
    Assert.False(options.IsolatedProfile);
    Assert.True(options.DefaultProfile);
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
    Assert.False(options.IsolatedProfile);
    Assert.False(options.DefaultProfile);
    Assert.True(options.NoOpen);
    Assert.True(options.NoTray);
    Assert.True(options.Staged);
    Assert.Equal(Path.GetFullPath(profile), LauncherOptions.Parse(["--data-root", profile], "").DataRoot);
  }

  [Fact]
  public void IsolatedProfileUsesAFreshTemporaryRootWithoutCreatingIt() {
    string local = Path.Combine(Path.GetTempPath(), "urd-local");
    string temporary = Path.Combine(Path.GetTempPath(), "urd-temporary");

    var first = LauncherOptions.Parse(["--isolated-profile", "--no-open"], local, temporary);
    var second = LauncherOptions.Parse(["--isolated-profile"], "", temporary);

    Assert.False(first.DefaultProfile);
    Assert.True(first.IsolatedProfile);
    Assert.True(first.NoOpen);
    Assert.Equal(temporary, Path.GetDirectoryName(first.DataRoot));
    Assert.StartsWith("urd-isolated-", Path.GetFileName(first.DataRoot), StringComparison.Ordinal);
    Assert.NotEqual(first.DataRoot, second.DataRoot);
    Assert.NotEqual(Path.Combine(local, "Urd", "profile"), first.DataRoot);
    Assert.False(Directory.Exists(first.DataRoot));
    Assert.False(Directory.Exists(second.DataRoot));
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
    Assert.Throws<ArgumentException>(() => LauncherOptions.Parse(
        ["--isolated-profile", "--data-root", profile], local));
    Assert.Throws<ArgumentException>(() => LauncherOptions.Parse(
        ["--data-root", profile, "--isolated-profile"], local));
    Assert.Throws<InvalidOperationException>(() => LauncherOptions.Parse(["--isolated-profile"], local, ""));
    Assert.Throws<InvalidOperationException>(() => LauncherOptions.Parse([], ""));
  }
}
