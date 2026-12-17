using Urd.Backend.Tests.Support;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class ProfileLaunchTests {
  [Fact]
  public async Task StartDoesNotInventALaunchForAnUnknownProfile() {
    using var profile = new TemporaryDatabase("urd-unknown");
    string root = Path.GetDirectoryName(profile.Path)!;
    using var error = new StringWriter();
    Assert.Equal(1, await ProfileCommand.RunAsync(["start", "--data-root", root], TextWriter.Null, error));
    Assert.Contains("launch", error.ToString(), StringComparison.OrdinalIgnoreCase);
    Assert.False(File.Exists(Path.Combine(root, "urd.lock")));
  }

  [Fact]
  public async Task ConcurrentStartWaitsForTheLeaseOwnerToPublishDiscovery() {
    if (!ProfileDiscovery.Supported)
      return;
    using var profile = new TemporaryDatabase("urd-concurrent-start");
    string root = Path.GetDirectoryName(profile.Path)!;
    using var lease = ProfileLease.Acquire(Path.Combine(root, "urd.lock"));
    using var output = new StringWriter();
    var start = ProfileLifecycle.RunAsync(root, ["start"], output, TextWriter.Null, null);
    await Task.Delay(1200); // Outlast the initial discovery query, including named pipe connection attempts.
    Assert.False(start.IsCompleted);
    Assert.Empty(output.ToString());

    await using var discovery = ProfileDiscovery.Listen(root, lease, 12345, CancellationToken.None);
    Assert.Equal(0, await start.WaitAsync(TimeSpan.FromSeconds(5)));
    Assert.Equal("http://127.0.0.1:12345", output.ToString().Trim());
  }

  [Theory]
  [InlineData("stop")]
  [InlineData("restart")]
  public async Task AgentCannotDrainItsOwnProfileThroughAnAlias(string action) {
    using var profile = new TemporaryDatabase("urd-agent");
    string root = Path.GetDirectoryName(profile.Path)!;
    using var error = new StringWriter();
    Assert.Equal(1, await ProfileLifecycle.RunAsync(Path.Combine(root, "."), [action], TextWriter.Null, error, root));
    Assert.Contains("external terminal", error.ToString(), StringComparison.Ordinal);
  }

  [Fact]
  public async Task OnlyAnEnrolledPortableLaunchCanAdmitDirectShutdownOnce() {
    using var profile = new TemporaryDatabase("urd-control");
    string root = Path.GetDirectoryName(profile.Path)!;
    int stops = 0;
    BuildManagement Create(bool portable) => new(root, () => Task.FromResult(0), () => stops++,
        null, null, null, null, null, null) { Portable = portable };
    await using var ordinary = Create(false);
    await using var enrolled = Create(true);
    Assert.Null(ordinary.StopPortable());
    Assert.Equal(0, stops);
    Assert.NotNull(enrolled.StopPortable());
    Assert.Null(enrolled.StopPortable());
    Assert.Equal(1, stops);
  }

  [Fact]
  public void LaunchMarkerIsPublishedAfterCommandSetup() {
    using var profile = new TemporaryDatabase("urd-publish-after-setup");
    string root = Path.GetDirectoryName(profile.Path)!;
    string home = Path.Combine(root, "home");
    var launch = new ProfileLaunch(Path.Combine(root, "Start"), ["--no-open"], false, Guid.NewGuid().ToString("N"), 42);
    bool setupCompleted = false;

    launch.Publish(root, () => {
      Assert.False(File.Exists(Path.Combine(root, ".urd-launch-id")));
      setupCompleted = true;
    }, home);

    Assert.True(setupCompleted);
    Assert.True(ProfileLaunch.Published(root, launch.Id));
    Assert.Equal(launch.Id, ProfileLaunch.Read(root, home).Id);
  }

  [Fact]
  public void StopReceiptMustMatchItsLaunchAndTakeoverRevokesIt() {
    using var profile = new TemporaryDatabase("urd-receipt");
    string root = Path.GetDirectoryName(profile.Path)!;
    string home = Path.Combine(root, "home");
    var launch = new ProfileLaunch(Path.Combine(root, "Start"), ["--no-open"], false, Guid.NewGuid().ToString("N"), 42);
    launch.Save(root, home);
    Assert.Equal(launch.Id, ProfileLaunch.Read(root, home).Id);
    Assert.False(launch.DrainedSuccessfully(root, "stop"));
    launch.Drained(root, "stop");
    Assert.True(launch.DrainedSuccessfully(root, "stop"));
    Assert.False(launch.DrainedSuccessfully(root, "other"));
    var next = launch with { Id = Guid.NewGuid().ToString("N") };
    next.Save(root, home);
    Assert.False(launch.DrainedSuccessfully(root, "stop"));
    ProfileLaunch.Revoke(root);
    Assert.ThrowsAny<IOException>(() => ProfileLaunch.Read(root, home));
  }

  [Fact]
  public void RestartRequiresBothLauncherAndRunnableServer() {
    using var profile = new TemporaryDatabase("urd-restart");
    string root = Path.GetDirectoryName(profile.Path)!;
    string launcher = Path.Combine(root, OperatingSystem.IsWindows() ? "Start.exe" : "Start.sh");
    string server = Path.Combine(root, "app", OperatingSystem.IsWindows() ? "Urd.Server.exe" : "Urd.Server");
    Directory.CreateDirectory(Path.GetDirectoryName(server)!);
    File.WriteAllText(launcher, "");
    if (!OperatingSystem.IsWindows())
      File.SetUnixFileMode(launcher, UnixFileMode.UserRead | UnixFileMode.UserExecute);
    var launch = new ProfileLaunch(launcher, ["--no-open"], false, Guid.NewGuid().ToString("N"), 42);
    Assert.Throws<IOException>(() => launch.StartInfo(root, "next"));
    File.WriteAllText(server, "");
    if (!OperatingSystem.IsWindows())
      File.SetUnixFileMode(server, UnixFileMode.UserRead | UnixFileMode.UserExecute);
    var start = launch.StartInfo(root, "next");
    string expected = Assert.IsType<string>(start.Environment["URD_EXPECTED_LAUNCH"]);
    string home = Path.Combine(root, "home");
    launch.Save(root, home);
    launch.Drained(root, "stop");
    ProfileLaunch.RequireLaunch(root, expected);
    (launch with { Id = Guid.NewGuid().ToString("N") }).Save(root, home);
    Assert.Throws<IOException>(() => ProfileLaunch.RequireLaunch(root, expected));
    File.Delete(launcher);
    Assert.Throws<IOException>(() => launch.StartInfo(root, "next"));
  }

  [Fact]
  public async Task DirectPortableStartCannotAcquireTheHostLease() {
    using var profile = new TemporaryDatabase("urd-portable-host-lock");
    string root = Path.GetDirectoryName(profile.Path)!;
    using var host = ProfileLease.Acquire(Path.Combine(root, "urd-host.lock"));
    var options = ServerOptions.Parse(["--portable", "--data-root", root, "--port", "0"]);
    using var stopping = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    await Assert.ThrowsAnyAsync<IOException>(() => Program.RunServerAsync(options, (_, _) => { }, stopping.Token));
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
    Assert.Throws<InvalidOperationException>(() => ProfileLaunch.CheckRecovery(root));
    store.Update(current => current with { ActiveTrial = null });
    ProfileLaunch.CheckRecovery(root);
  }

  [Fact]
  public void InterruptedTrialUsesEnrolledHostsCustomStatePath() {
    using var profile = new TemporaryDatabase("urd-custom-interrupted");
    string root = Path.GetDirectoryName(profile.Path)!;
    string home = Path.Combine(root, "home");
    string builds = Path.Combine(root, "builds");
    string statePath = Path.Combine(root, "state", "host.json");
    string[] arguments = ["--host", "--data-root", root, "--builds-root", builds, "--state-file", statePath, "--port", "0"];
    BuildHostOptions options = BuildHostOptions.Parse(arguments);
    new BuildHostStateStore(options.StatePath).Update(current => current with {
      CurrentBuildId = "A",
      ActiveTrial = new("trial", "B", "A", DateTimeOffset.UtcNow, null, null, null, BuildHostProtocol.Pending, "backup")
    });
    new ProfileLaunch(null, arguments, false, Guid.NewGuid().ToString("N"), 42).Save(root, home);

    Assert.Throws<InvalidOperationException>(() => ProfileLaunch.CheckRecovery(root, home));
  }

  [Fact]
  public void SupervisorFollowsConfirmedStateNotLastHostOrNewestBuild() {
    using var profile = new TemporaryDatabase("urd-supervisor");
    string root = Path.GetDirectoryName(profile.Path)!;
    var options = new BuildHostOptions(root, 0, Path.Combine(root, "builds"), null, Path.Combine(root, "state"),
        TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), true, null);
    var state = new BuildHostStateStore(options.StatePath);
    string AddBuild(string id) {
      string app = Path.Combine(options.BuildsRoot, id, "app");
      Directory.CreateDirectory(Path.Combine(app, "wwwroot"));
      File.WriteAllText(Path.Combine(app, "wwwroot", "index.html"), "");
      string server = Path.Combine(app, OperatingSystem.IsWindows() ? "Urd.Server.exe" : "Urd.Server");
      File.WriteAllText(server, "");
      if (!OperatingSystem.IsWindows())
        File.SetUnixFileMode(server, UnixFileMode.UserRead | UnixFileMode.UserExecute);
      return server;
    }
    string first = AddBuild("A");
    string second = AddBuild("B");
    AddBuild("C");
    Assert.Throws<IOException>(() => ProfileLaunch.Supervisor(options));
    state.Update(current => current with { CurrentBuildId = "A" });
    Assert.Equal(first, ProfileLaunch.Supervisor(options));
    state.Update(current => current with { CurrentBuildId = "B" });
    File.Delete(first);
    Assert.Equal(second, ProfileLaunch.Supervisor(options));
    File.Delete(second);
    Assert.Throws<IOException>(() => ProfileLaunch.Supervisor(options));
  }
}
