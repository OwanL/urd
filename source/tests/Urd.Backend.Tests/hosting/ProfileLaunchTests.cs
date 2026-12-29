using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class ProfileLaunchTests {
  [Theory]
  [InlineData("URD_EXPECTED_LAUNCH")]
  [InlineData("URD_LAUNCH_ID")]
  public async Task OldResumeRequestsAreRejectedBeforeOpeningTheStore(string variable) {
    using var profile = new TemporaryDatabase("urd-stale-resume");
    string root = Path.GetDirectoryName(profile.Path)!;
    await using var server = new ServerProcess(["--portable", "--data-root", root, "--port", "0"],
        new Dictionary<string, string> { [variable] = Guid.NewGuid().ToString("N") });
    Assert.Equal(1, await server.WaitForExitAsync());
    Assert.Contains("saved launch", await server.ReadErrorsAsync(), StringComparison.Ordinal);
    Assert.False(File.Exists(Path.Combine(root, "urd.sqlite")));
  }

  [Theory]
  [InlineData("urd-host.lock")]
  [InlineData("urd.lock")]
  public async Task PortableStartExplainsAnOccupiedProfile(string lease) {
    using var profile = new TemporaryDatabase("urd-portable-host-lock");
    string root = Path.GetDirectoryName(profile.Path)!;
    using var owner = ProfileLease.Acquire(Path.Combine(root, lease));
    await using var server = new ServerProcess(["--portable", "--data-root", root, "--port", "0"]);
    Assert.Equal(1, await server.WaitForExitAsync());
    string error = (await server.ReadErrorsAsync()).Trim();
    Assert.Contains("profile is already in use", error, StringComparison.Ordinal);
    Assert.DoesNotContain('\n', error);
    Assert.False(File.Exists(Path.Combine(root, "urd.sqlite")));
  }

  [Fact]
  public void InterruptedTrialRequiresHostRecoveryBeforeDirectStart() {
    using var profile = new TemporaryDatabase("urd-interrupted");
    string root = Path.GetDirectoryName(profile.Path)!;
    var store = new BuildHostStateStore(Path.Combine(root, "host-state.json"));
    store.Update(current => current with {
      CurrentBuildId = "A",
      ActiveTrial = new("trial", "B", "A", DateTimeOffset.UtcNow, null, null, null, BuildHostProtocol.Pending, "backup")
    });
    Assert.Throws<InvalidOperationException>(() => HostRecovery.Check(root));
    store.Update(current => current with { ActiveTrial = null });
    HostRecovery.Check(root);
  }

  [Fact]
  public void AnUntrustedBackupDirectoryIsNotEvidenceOfACleanInstall() {
    if (OperatingSystem.IsWindows()) return;
    using var profile = new TemporaryDatabase("urd-backup-link");
    string root = Path.GetDirectoryName(profile.Path)!;
    string target = Directory.CreateDirectory(Path.Combine(root, "unrelated")).FullName;
    Directory.CreateSymbolicLink(Path.Combine(root, "host-backups"), target);
    Assert.Throws<InvalidOperationException>(() => HostRecovery.Check(root));
    Assert.Throws<InvalidOperationException>(() => HostRecovery.Check(root, Path.Combine(root, "host-state.json")));
  }

  [Fact]
  public void ManagerCannotOptIn() {
    Assert.False(StandaloneLaunch.Managed(["HOME", "PATH"]));
    foreach (string key in new[] { "INVOCATION_ID", "NOTIFY_SOCKET", "SUPERVISOR_ENABLED", "URD_HOST_PID", "URD_SYSTEMD_PROFILE_KEY" })
      Assert.True(StandaloneLaunch.Managed([key]));
  }

  [Fact]
  public void LegacyCustomStateSurvivesRetiringLaunchData() {
    using var profile = new TemporaryDatabase("urd-custom-interrupted");
    string root = Path.GetDirectoryName(profile.Path)!;
    string home = Path.Combine(root, "home");
    string state = Path.Combine(root, "state", "custom.json");
    string legacy = HostRecovery.UserFile(root, "launches", home);
    Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
    string id = Guid.NewGuid().ToString("N");
    string[] args = ["--host", "--standalone", "--data-root", root, "--builds-root", root, "--state-file", state, "--port", "0"];
    File.WriteAllText(legacy, JsonSerializer.Serialize(new { Id = id, Arguments = args }));
    string marker = Path.Combine(root, ".urd-launch-id");
    File.WriteAllText(marker, id);
    Assert.Throws<InvalidOperationException>(() => HostRecovery.Check(root, home: home));
    var store = new BuildHostStateStore(state);
    string attempt = Guid.NewGuid().ToString("N");
    store.Update(current => current with {
      CurrentBuildId = "A",
      ActiveTrial = new(attempt, "B", "A", DateTimeOffset.UtcNow, null, null, null, BuildHostProtocol.Starting, profile.Path)
    });
    Assert.Throws<InvalidOperationException>(() => HostRecovery.Check(root, state, home));
    Assert.True(File.Exists(legacy));
    store.Update(current => current with {
      ActiveTrial = current.ActiveTrial! with { DbBackupPath = BuildHostRestore.DatabaseBackupPath(root, attempt) }
    });
    Assert.Throws<InvalidOperationException>(() => HostRecovery.Check(root, home: home));
    Assert.Throws<InvalidOperationException>(() => HostRecovery.Check(root, Path.Combine(root, "host-state.json"), home));
    HostRecovery.Check(root, state, home);
    Assert.False(File.Exists(legacy));
    Assert.False(File.Exists(marker));
    Assert.DoesNotContain("Arguments", File.ReadAllText(HostRecovery.UserFile(root, "hosts", home)), StringComparison.Ordinal);
    Assert.Throws<InvalidOperationException>(() => HostRecovery.Check(root, home: home));
    store.Update(current => current with { ActiveTrial = null });
    HostRecovery.Check(root, home: home);
    File.Delete(state);
    Assert.Throws<InvalidOperationException>(() => HostRecovery.Check(root, home: home));
    Assert.Throws<InvalidOperationException>(() => HostRecovery.Check(root, state, home));
  }

  [Theory]
  [InlineData("missing")]
  [InlineData("mismatch")]
  [InlineData("binding")]
  [InlineData("broken")]
  [InlineData("empty")]
  public void InconsistentRecoveryRecordsAreNotFirstRun(string failure) {
    using var profile = new TemporaryDatabase("urd-recovery");
    string root = Path.GetDirectoryName(profile.Path)!;
    string state = Path.Combine(root, "custom.json");
    string home = Path.Combine(root, "home");
    HostRecovery.Check(root, home: home);
    File.WriteAllText(state, "{\"currentBuildId\":\"A\"}");
    HostRecovery.Bind(root, state, home);
    string marker = Path.Combine(root, ".urd-host-id");
    switch (failure) {
      case "missing": File.Delete(marker); break;
      case "mismatch": File.WriteAllText(marker, Guid.NewGuid().ToString("N")); break;
      case "binding": File.Delete(HostRecovery.UserFile(root, "hosts", home)); break;
      case "broken": File.WriteAllText(state, "{"); break;
      case "empty": File.WriteAllText(state, "{}"); break;
    }
    Assert.Throws<InvalidOperationException>(() => HostRecovery.Check(root, home: home));
    if (failure != "missing")
      Assert.Throws<InvalidOperationException>(() => HostRecovery.Check(root, state, home));
  }
}
