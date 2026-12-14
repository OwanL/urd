using Urd.Backend.Tests.Support;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class HostControlTests {
  [Fact]
  public void ManagerAndUnknownScopesCannotOptIn() {
    string[] session = ["0::/user.slice/user-1000.slice/session-2.scope"];
    Assert.True(StandaloneLaunch.IsUserSession(session, []));
    Assert.False(StandaloneLaunch.IsUserSession([], []));
    Assert.False(StandaloneLaunch.IsUserSession(["0::/system.slice/urd.service"], []));
    foreach (string key in new[] { "INVOCATION_ID", "NOTIFY_SOCKET", "SUPERVISOR_ENABLED", "URD_HOST_PID" })
      Assert.False(StandaloneLaunch.IsUserSession(session, [key]));
  }

  [Fact]
  public async Task DirectServerDoesNotAcceptLifecycleCommands() {
    if (!ProfileDiscovery.Supported) return;
    using var profile = new TemporaryDatabase("urd-direct");
    string root = Path.GetDirectoryName(profile.Path)!;
    using var lease = new FileStream(Path.Combine(root, "urd.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
    await using var builds = new BuildManagement(root, () => Task.FromResult(0), () => Assert.Fail(),
        null, null, null, null, null, null);
    using var store = TestStore.Open(profile);
    var operations = new ProfileOperations(root, builds, new Urd.Core.Preferences.PreferenceManager(store), store);
    await using var listener = ProfileDiscovery.Listen(root, lease, 12345, CancellationToken.None, operations);
    Assert.Equal(1, await ProfileCommand.RunAsync(["stop", "--data-root", root], TextWriter.Null, TextWriter.Null));
    Assert.NotNull(await ProfileDiscovery.FindAsync(root));
    Assert.Null(await builds.ApplyAsync(["restart"]));
  }

  [Fact]
  public async Task OnlyLiveAttemptCanBeDecidedAndAnotherCommandCannotOvertakeShutdown() {
    using var profile = new TemporaryDatabase("urd-attempt");
    string root = Path.GetDirectoryName(profile.Path)!;
    string path = Path.Combine(root, "host.json");
    var store = new BuildHostStateStore(path);
    DateTimeOffset now = DateTimeOffset.UtcNow;
    store.Update(_ => new BuildHostState("old", ActiveTrial: new("current", "trial", "old", now, now, now,
        now.AddMinutes(2), BuildHostProtocol.AwaitingConfirmation, Path.Combine(root, "backup"))));
    int shutdowns = 0;
    await using var builds = new BuildManagement(root, () => Task.FromResult(0), () => shutdowns++,
        path, root, null, "trial", "current", null);
    byte[] summary = ProfileCommand.BuildSummary(await builds.StatusAsync());
    using var response = System.Text.Json.JsonDocument.Parse(summary);
    Assert.Equal("current", response.RootElement.GetProperty("AttemptId").GetString());
    Assert.Null(await builds.ApplyAsync(["keep", "wrong"]));
    Assert.Null(await builds.ApplyAsync(["rollback", "wrong"]));
    Assert.Equal(0, shutdowns);
    Assert.Equal("current", await builds.ApplyAsync(["rollback", "current"]));
    Assert.Equal(BuildHostProtocol.RollingBack, store.Read().ActiveTrial?.Phase);
    Assert.Null(await builds.ApplyAsync(["keep", "current"]));
    Assert.Null(await builds.ApplyAsync(["stop"]));
    Assert.Equal(1, shutdowns);
  }

  [Fact]
  public async Task StopRequiresTheOriginalLeaseAndAnExclusiveRelease() {
    if (!ProfileDiscovery.Supported) return;
    using var profile = new TemporaryDatabase("urd-stop");
    string path = Path.Combine(Path.GetDirectoryName(profile.Path)!, "urd.lock");
    using var owner = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
    using var observed = LinuxProfileLease.OpenRegularFile(path);
    Assert.False(LinuxProfileLease.TakeReleasedLease(observed, path));
    await owner.DisposeAsync();
    using (var replacement = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
      Assert.False(LinuxProfileLease.TakeReleasedLease(observed, path));
    Assert.True(LinuxProfileLease.TakeReleasedLease(observed, path));
    File.Move(path, path + ".old");
    using var different = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
    Assert.False(LinuxProfileLease.TakeReleasedLease(observed, path));
  }

  [Fact]
  public async Task ExpiredAttemptCannotBeKeptOrStoppedAsALiveTrial() {
    using var profile = new TemporaryDatabase("urd-expired");
    string root = Path.GetDirectoryName(profile.Path)!;
    string path = Path.Combine(root, "host.json");
    var store = new BuildHostStateStore(path);
    DateTimeOffset now = DateTimeOffset.UtcNow;
    store.Update(_ => new BuildHostState("old", ActiveTrial: new("expired", "trial", "old", now, now, now,
        now, BuildHostProtocol.AwaitingConfirmation, Path.Combine(root, "backup"))));
    await using var builds = new BuildManagement(root, () => Task.FromResult(0), () => Assert.Fail(),
        path, root, null, "trial", "expired", null);
    Assert.Null(await builds.ApplyAsync(["keep", "expired"]));
    Assert.Null(await builds.ApplyAsync(["stop"]));
    Assert.Null(await builds.ApplyAsync(["rollback", "expired"]));
    Assert.Equal(BuildHostProtocol.AwaitingConfirmation, store.Read().ActiveTrial?.Phase);
  }
}
