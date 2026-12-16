using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class BuildHostTests {
  [Fact]
  public async Task SelectedBuildIsNotReadyUntilItsCurrentLaunchReportsReadiness() {
    if (OperatingSystem.IsWindows()) return;
    using var fixture = new HostFixture();
    fixture.Build("old", "exit 17");
    Assert.Equal(17, await BuildHost.RunAsync(fixture.Options));
    Assert.Equal("old", fixture.Store.Read().CurrentBuildId);
    Assert.Null(fixture.Store.Read().CurrentBuildReadyAtUtc);

    fixture.Build("old", "echo '{\"event\":\"urd-ready\",\"origin\":\"http://127.0.0.1:44444\"}'");
    Assert.Equal(0, await BuildHost.RunAsync(fixture.Options));
    Assert.NotNull(fixture.Store.Read().CurrentBuildReadyAtUtc);

    fixture.Build("old", "echo '{\"event\":\"other\"}'; exit 17");
    Assert.Equal(17, await BuildHost.RunAsync(fixture.Options));
    Assert.Null(fixture.Store.Read().CurrentBuildReadyAtUtc);
  }

  [Fact]
  public async Task StartLatestChoosesNewestCompatibleNativeBuildOverExistingState() {
    if (OperatingSystem.IsWindows()) return;
    using var fixture = new HostFixture();
    fixture.Build("old", "exit 17", RuntimeInformation.RuntimeIdentifier, DateTimeOffset.UnixEpoch);
    fixture.Build("compatible", "touch launched; echo '{\"event\":\"urd-ready\",\"origin\":\"http://127.0.0.1:44444\"}'",
        RuntimeInformation.RuntimeIdentifier,
        new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    fixture.Build("foreign", "touch launched", "win-x64", new DateTimeOffset(2026, 1, 3, 0, 0, 0, TimeSpan.Zero));
    fixture.Build("incompatible", "touch launched", RuntimeInformation.RuntimeIdentifier,
        new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero), 35);
    fixture.InitialState();

    Assert.Equal(0, await BuildHost.RunAsync(fixture.Options with { StartLatest = true }));
    Assert.Equal("compatible", fixture.Store.Read().CurrentBuildId);
    Assert.NotNull(fixture.Store.Read().CurrentBuildReadyAtUtc);
    Assert.Equal("old", fixture.Store.Read().PreviousBuildId);
    Assert.True(File.Exists(Path.Combine(fixture.Options.BuildsRoot, "compatible", "app", "launched")));
    Assert.False(File.Exists(Path.Combine(fixture.Options.BuildsRoot, "foreign", "app", "launched")));
    Assert.False(File.Exists(Path.Combine(fixture.Options.BuildsRoot, "incompatible", "app", "launched")));
  }

  [Fact]
  public async Task StartLatestFailsWhenNoCompatibleNativeBuildExists() {
    if (OperatingSystem.IsWindows()) return;
    using var fixture = new HostFixture();
    fixture.Build("old", "exit 0", "win-x64", DateTimeOffset.UtcNow);
    fixture.Build("newer", "touch launched", RuntimeInformation.RuntimeIdentifier, DateTimeOffset.UtcNow, 35);
    fixture.InitialState();

    await Assert.ThrowsAsync<InvalidOperationException>(() => BuildHost.RunAsync(fixture.Options with { StartLatest = true }));
    Assert.Equal("old", fixture.Store.Read().CurrentBuildId);
    Assert.False(File.Exists(Path.Combine(fixture.Options.BuildsRoot, "newer", "app", "launched")));
  }

  [Fact]
  public async Task StartLatestWithHeldProfileLeaseDoesNotLaunchOrMutateState() {
    if (OperatingSystem.IsWindows()) return;
    using var fixture = new HostFixture();
    fixture.Build("old", "exit 0");
    fixture.Build("newest", "touch launched", RuntimeInformation.RuntimeIdentifier);
    fixture.InitialState();
    byte[] before = await File.ReadAllBytesAsync(fixture.Options.StatePath);
    using var lease = new FileStream(Path.Combine(fixture.Options.DataRoot, "urd.lock"), FileMode.OpenOrCreate,
        FileAccess.ReadWrite, FileShare.None);

    await Assert.ThrowsAsync<IOException>(() => BuildHost.RunAsync(fixture.Options with {
      StartLatest = true, ProfileLeaseTimeout = TimeSpan.Zero
    }));
    Assert.Equal(before, await File.ReadAllBytesAsync(fixture.Options.StatePath));
    Assert.False(File.Exists(Path.Combine(fixture.Options.BuildsRoot, "newest", "app", "launched")));
  }

  [Fact]
  public async Task StartLatestRejectsAnotherProfilesTrialBeforeRestoringOrDeletingBackups() {
    using var fixture = new HostFixture();
    using var other = new HostFixture();
    other.Trial(BuildHostProtocol.AwaitingConfirmation);
    var options = fixture.Options with { StatePath = other.Options.StatePath, StartLatest = true };

    await Assert.ThrowsAsync<InvalidOperationException>(() => BuildHost.RunAsync(options));
    Assert.Equal(37, fixture.DatabaseVersion());
    Assert.True(File.Exists(other.Backup));
    Assert.Equal(BuildHostProtocol.AwaitingConfirmation, other.Store.Read().ActiveTrial?.Phase);
  }

  [Fact]
  public async Task StartLatestRestoresInterruptedTrialBeforeLaunchingTheNewestBuildEvenIfItWasTheCandidate() {
    if (OperatingSystem.IsWindows()) return;
    using var fixture = new HostFixture();
    fixture.Build("candidate", """
        test ! -e "$2/host-backups/attempt.sqlite" || exit 17
        echo '{"event":"urd-ready","origin":"http://127.0.0.1:44444"}'
        """, RuntimeInformation.RuntimeIdentifier);
    var options = fixture.Options with { StatePath = Path.Combine(fixture.Options.BuildsRoot, "custom.json"), StartLatest = true };
    var state = new BuildHostStateStore(options.StatePath);
    fixture.Trial(BuildHostProtocol.AwaitingConfirmation);
    File.Move(fixture.Options.StatePath, options.StatePath);

    Assert.Equal(0, await BuildHost.RunAsync(options));
    Assert.Equal(36, fixture.DatabaseVersion());
    BuildHostState result = state.Read();
    Assert.Null(result.ActiveTrial);
    Assert.Equal("rolled-back", result.LastOutcome?.Status);
    Assert.Equal("old", result.PreviousBuildId);
    Assert.Equal("candidate", result.CurrentBuildId);
    Assert.NotNull(result.CurrentBuildReadyAtUtc);
  }

  [Fact]
  public async Task InterruptedTrialRestoresDatabaseAndRemovesWal() {
    if (OperatingSystem.IsWindows()) return;
    using var fixture = new HostFixture();
    fixture.Build("old", "exit 0");
    fixture.Build("candidate", "echo candidate-crashed >&2; exit 7");
    fixture.Trial("starting");
    // A fresh host rolls back an interrupted trial before launching the old build.
    await BuildHost.RunAsync(fixture.Options);
    var state = fixture.Store.Read();
    Assert.Equal("old", state.CurrentBuildId);
    Assert.Equal("Host restarted during unconfirmed trial", state.LastOutcome?.Reason);
    Assert.Equal(36, fixture.DatabaseVersion());
    Assert.False(File.Exists(fixture.Database + "-wal"));
    Assert.False(File.Exists(fixture.Database + "-shm"));
  }

  [Fact]
  public async Task SwitchCrashRecordsLogAndRestoresDatabase() {
    if (OperatingSystem.IsWindows()) return;
    using var fixture = new HostFixture();
    fixture.Build("old", "if [ ! -e \"$URD_HOST_STATE.switched\" ]; then touch \"$URD_HOST_STATE.switched\"; while [ ! -e \"$URD_HOST_STATE.continue\" ]; do sleep 0.02; done; exit 42; fi; exit 0");
    fixture.Build("candidate", "echo candidate-crashed >&2; exit 7");
    fixture.InitialState();
    Task<int> host = BuildHost.RunAsync(fixture.Options);
    await fixture.ReleaseTrialAsync();
    Assert.Equal(0, await host.WaitAsync(TimeSpan.FromSeconds(10)));
    var state = fixture.Store.Read();
    Assert.Equal("Candidate exited with code 7 during trial", state.LastOutcome?.Reason);
    Assert.Contains("candidate-crashed", state.LastOutcome?.StartupLogTail);
    Assert.Equal(36, fixture.DatabaseVersion());
    Assert.False(File.Exists(fixture.Database + "-wal"));
    Assert.False(File.Exists(fixture.Database + "-shm"));
  }

  [Fact]
  public async Task ConfirmationTimeoutStopsCandidateAndRestartsPreviousBuild() {
    if (OperatingSystem.IsWindows()) return;
    using var fixture = new HostFixture();
    fixture.Build("old", "if [ ! -e \"$URD_HOST_STATE.switched\" ]; then touch \"$URD_HOST_STATE.switched\"; while [ ! -e \"$URD_HOST_STATE.continue\" ]; do sleep 0.02; done; exit 42; fi; exit 0");
    fixture.Build("candidate", "echo '{\"event\":\"urd-ready\"}'; exec sleep 30");
    fixture.InitialState();
    Task<int> host = BuildHost.RunAsync(fixture.Options with { TrialTimeout = TimeSpan.FromMilliseconds(500) });
    await fixture.ReleaseTrialAsync();
    Assert.Equal(0, await host.WaitAsync(TimeSpan.FromSeconds(10)));
    Assert.Equal("Confirmation timed out (dead-man's-switch)", fixture.Store.Read().LastOutcome?.Reason);
    Assert.Equal(36, fixture.DatabaseVersion());
  }

  [Fact]
  public async Task StartupTimeoutStopsCandidateAndRestoresPreviousBuild() {
    if (OperatingSystem.IsWindows()) return;
    using var fixture = new HostFixture();
    fixture.Build("old", "if [ ! -e \"$URD_HOST_STATE.switched\" ]; then touch \"$URD_HOST_STATE.switched\"; while [ ! -e \"$URD_HOST_STATE.continue\" ]; do sleep 0.02; done; exit 42; fi; exit 0");
    fixture.Build("candidate", "exec sleep 30");
    fixture.InitialState();
    Task<int> host = BuildHost.RunAsync(fixture.Options with { StartupTimeout = TimeSpan.FromMilliseconds(500) });
    await fixture.ReleaseTrialAsync();
    Assert.Equal(0, await host.WaitAsync(TimeSpan.FromSeconds(10)));
    Assert.Equal("Startup timed out before server became ready", fixture.Store.Read().LastOutcome?.Reason);
    Assert.Equal(36, fixture.DatabaseVersion());
  }

  [Fact]
  public async Task InterruptedTrialDoesNotRestoreOverAnOwnedProfile() {
    if (OperatingSystem.IsWindows()) return;
    using var fixture = new HostFixture();
    fixture.Build("old", "exit 0");
    fixture.InitialState();
    fixture.Trial("starting");
    using var lease = new FileStream(Path.Combine(fixture.Options.DataRoot, "urd.lock"), FileMode.OpenOrCreate,
        FileAccess.ReadWrite, FileShare.None);
    byte[] before = await File.ReadAllBytesAsync(fixture.Database);
    await Assert.ThrowsAsync<IOException>(() => BuildHost.RunAsync(fixture.Options with { ProfileLeaseTimeout = TimeSpan.Zero }));
    Assert.Equal(before, await File.ReadAllBytesAsync(fixture.Database));
    Assert.True(File.Exists(fixture.Backup));
    Assert.NotNull(fixture.Store.Read().ActiveTrial);
  }

  [Fact]
  public async Task ReadyCandidateCanBeConfirmed() {
    if (OperatingSystem.IsWindows()) return;
    using var fixture = new HostFixture();
    // Deliver the original child's buffered ready line after publication of the pending switch.
    fixture.Build("old", """
        [ ! -e "$URD_HOST_STATE.switched" ] || exit 0
        touch "$URD_HOST_STATE.switched"
        while [ ! -e "$URD_HOST_STATE.continue" ]; do sleep 0.02; done
        echo '{"event":"urd-ready"}'
        exit 42
        """);
    fixture.Build("candidate", "echo '{\"event\":\"urd-ready\"}'; while [ ! -e \"$URD_HOST_STATE.confirmed\" ]; do sleep 0.02; done; exit 0");
    fixture.InitialState();
    Task<int> host = BuildHost.RunAsync(fixture.Options);
    await fixture.ReleaseTrialAsync();
    for (int i = 0; i < 200 && fixture.Store.Read().ActiveTrial?.Phase != BuildHostProtocol.AwaitingConfirmation; i++)
      await Task.Delay(10);
    var pending = fixture.Store.Read();
    fixture.Store.Update(state => state.ActiveTrial?.Phase == BuildHostProtocol.AwaitingConfirmation
        ? state with { ActiveTrial = state.ActiveTrial with { Phase = BuildHostProtocol.Confirmed } } : state);
    await fixture.ReleaseConfirmedAsync();
    Assert.Equal(0, await host.WaitAsync(TimeSpan.FromSeconds(10)));
    Assert.NotNull(pending.CurrentBuildReadyAtUtc);
    Assert.NotNull(pending.ActiveTrial?.ReadyAtUtc);
    var result = fixture.Store.Read();
    Assert.Equal("candidate", result.CurrentBuildId);
    Assert.Equal(pending.ActiveTrial.ReadyAtUtc, result.CurrentBuildReadyAtUtc);
    Assert.Equal("old", result.PreviousBuildId);
    Assert.Null(result.ActiveTrial);
    Assert.Equal("promoted", result.LastOutcome?.Status);
    Assert.False(File.Exists(fixture.Backup));
  }

  [Fact]
  public async Task SwitchCrashRestoresExistingCookieSidecarBytesAndPermissions() {
    if (OperatingSystem.IsWindows()) return;
    using var fixture = new HostFixture();
    byte[] originalCookies = "[{\"name\":\"sid\",\"value\":\"legacy\"}]"u8.ToArray();
    await File.WriteAllBytesAsync(fixture.Cookies, originalCookies);
    string staging = fixture.Cookies + ".old.staging";
    await File.WriteAllTextAsync(staging, "transient-stage");
    fixture.Build("old", "if [ ! -e \"$URD_HOST_STATE.switched\" ]; then touch \"$URD_HOST_STATE.switched\"; while [ ! -e \"$URD_HOST_STATE.continue\" ]; do sleep 0.02; done; exit 42; fi; exit 0");
    fixture.Build("candidate", $"printf 'urd-secret-v1:encrypted' > \"{fixture.Cookies}\"; exit 7");
    fixture.InitialState();
    Task<int> host = BuildHost.RunAsync(fixture.Options);
    await fixture.ReleaseTrialAsync();
    Assert.Equal(0, await host.WaitAsync(TimeSpan.FromSeconds(10)));
    Assert.Equal(36, fixture.DatabaseVersion());
    Assert.Equal(originalCookies, await File.ReadAllBytesAsync(fixture.Cookies));
    Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(fixture.Cookies));
    Assert.Equal("transient-stage", await File.ReadAllTextAsync(staging));
    Assert.False(File.Exists(fixture.Backup));
    Assert.False(File.Exists(fixture.CookieBackup));
  }

  [Fact]
  public async Task SwitchCrashRemovesCookieSidecarWhenPreviouslyAbsent() {
    if (OperatingSystem.IsWindows()) return;
    using var fixture = new HostFixture();
    Assert.False(File.Exists(fixture.Cookies));
    fixture.Build("old", "if [ ! -e \"$URD_HOST_STATE.switched\" ]; then touch \"$URD_HOST_STATE.switched\"; while [ ! -e \"$URD_HOST_STATE.continue\" ]; do sleep 0.02; done; exit 42; fi; exit 0");
    fixture.Build("candidate", $"printf 'urd-secret-v1:created' > \"{fixture.Cookies}\"; exit 7");
    fixture.InitialState();
    Task<int> host = BuildHost.RunAsync(fixture.Options);
    await fixture.ReleaseTrialAsync();
    Assert.Equal(0, await host.WaitAsync(TimeSpan.FromSeconds(10)));
    Assert.Equal(36, fixture.DatabaseVersion());
    Assert.False(File.Exists(fixture.Cookies));
    Assert.False(File.Exists(fixture.CookieBackup));
  }

  [Fact]
  public async Task ReadyCandidateConfirmationDeletesCookieBackup() {
    if (OperatingSystem.IsWindows()) return;
    using var fixture = new HostFixture();
    await File.WriteAllTextAsync(fixture.Cookies, "[{\"name\":\"sid\",\"value\":\"before\"}]");
    fixture.Build("old", "if [ ! -e \"$URD_HOST_STATE.switched\" ]; then touch \"$URD_HOST_STATE.switched\"; while [ ! -e \"$URD_HOST_STATE.continue\" ]; do sleep 0.02; done; exit 42; fi; exit 0");
    fixture.Build("candidate", "echo '{\"event\":\"urd-ready\"}'; while [ ! -e \"$URD_HOST_STATE.confirmed\" ]; do sleep 0.02; done; exit 0");
    fixture.InitialState();
    Task<int> host = BuildHost.RunAsync(fixture.Options);
    await fixture.ReleaseTrialAsync();
    for (int i = 0; i < 200 && fixture.Store.Read().ActiveTrial?.Phase != BuildHostProtocol.AwaitingConfirmation; i++)
      await Task.Delay(10);
    Assert.True(File.Exists(fixture.CookieBackup));
    fixture.Store.Update(state => state.ActiveTrial?.Phase == BuildHostProtocol.AwaitingConfirmation
        ? state with { ActiveTrial = state.ActiveTrial with { Phase = BuildHostProtocol.Confirmed } } : state);
    await fixture.ReleaseConfirmedAsync();
    Assert.Equal(0, await host.WaitAsync(TimeSpan.FromSeconds(10)));
    Assert.False(File.Exists(fixture.Backup));
    Assert.False(File.Exists(fixture.CookieBackup));
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task MissingCookieBackupFailsClosedBeforeRestoringDatabase(bool startLatest) {
    if (OperatingSystem.IsWindows()) return;
    using var fixture = new HostFixture();
    await File.WriteAllTextAsync(fixture.Cookies, "urd-secret-v1:candidate");
    fixture.Build("old", "exit 0");
    fixture.InitialState();
    fixture.Trial("starting", new BuildCookieBackup(true, fixture.CookieBackup));
    await Assert.ThrowsAsync<FileNotFoundException>(() => BuildHost.RunAsync(fixture.Options with { StartLatest = startLatest }));
    Assert.Equal(37, fixture.DatabaseVersion());
    Assert.Equal("urd-secret-v1:candidate", await File.ReadAllTextAsync(fixture.Cookies));
    Assert.NotNull(fixture.Store.Read().ActiveTrial);
  }

  [Fact]
  public async Task InterruptedTrialRestoresCookieSidecarAndDeletesBackup() {
    if (OperatingSystem.IsWindows()) return;
    using var fixture = new HostFixture();
    await File.WriteAllTextAsync(fixture.Cookies, "urd-secret-v1:candidate");
    await File.WriteAllTextAsync(fixture.CookieBackup, "[{\"name\":\"sid\",\"value\":\"prior\"}]");
    fixture.Build("old", "exit 0");
    fixture.InitialState();
    fixture.Trial("starting", new BuildCookieBackup(true, fixture.CookieBackup));
    await BuildHost.RunAsync(fixture.Options);
    Assert.Equal(36, fixture.DatabaseVersion());
    Assert.Equal("[{\"name\":\"sid\",\"value\":\"prior\"}]", await File.ReadAllTextAsync(fixture.Cookies));
    Assert.False(File.Exists(fixture.Backup));
    Assert.False(File.Exists(fixture.CookieBackup));
  }

  private sealed class HostFixture : IDisposable {
    private readonly string root = Path.Combine(Path.GetTempPath(), "urd-host-test-" + Guid.NewGuid().ToString("N"));
    internal string Backup => Path.Combine(Options.DataRoot, "host-backups", "attempt.sqlite");
    internal string CookieBackup => BuildHostRestore.CookieBackupPath(Backup);
    internal string Database => Path.Combine(root, "profile", "urd.sqlite");
    internal string Cookies => Path.Combine(root, "profile", BuildHostRestore.CookieFileName);
    internal BuildHostOptions Options => new(Path.Combine(root, "profile"), 0, Path.Combine(root, "builds"), null,
        Path.Combine(root, "profile", "host-state.json"), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3), true, null);
    internal BuildHostStateStore Store => new(Options.StatePath);

    internal HostFixture() {
      Directory.CreateDirectory(Options.DataRoot);
      CreateDatabase(Database, 37);
      File.WriteAllText(Database + "-wal", "candidate wal");
      File.WriteAllText(Database + "-shm", "candidate shm");
      Directory.CreateDirectory(Path.GetDirectoryName(Backup)!);
      CreateDatabase(Backup, 36);
    }

    private static void CreateDatabase(string path, int version) {
      using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
      connection.Open();
      using var command = connection.CreateCommand();
      command.CommandText = $"CREATE TABLE example (value INTEGER); PRAGMA user_version = {version};";
      command.ExecuteNonQuery();
    }

    internal int DatabaseVersion() {
      using var connection = new SqliteConnection($"Data Source={Database};Pooling=False");
      connection.Open();
      using var command = connection.CreateCommand();
      command.CommandText = "PRAGMA integrity_check";
      Assert.Equal("ok", command.ExecuteScalar());
      command.CommandText = "PRAGMA user_version";
      return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    internal void Build(string id, string script, string? rid = null, DateTimeOffset? builtAtUtc = null, int? schemaVersion = null) {
      string directory = Path.Combine(Options.BuildsRoot, id);
      string app = Path.Combine(directory, "app");
      Directory.CreateDirectory(Path.Combine(app, "wwwroot"));
      File.WriteAllText(Path.Combine(app, "wwwroot", "index.html"), "ok");
      string executable = Path.Combine(app, "Urd.Server");
      File.WriteAllText(executable, "#!/bin/sh\n" + script + "\n");
      if (!OperatingSystem.IsWindows())
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
      if (rid is not null)
        File.WriteAllText(Path.Combine(directory, "build-manifest.json"), JsonSerializer.Serialize(
            new BuildManifest(1, id, rid, builtAtUtc ?? DateTimeOffset.UtcNow, schemaVersion, null, null, null), JsonSerializerOptions.Web));
    }

    internal void InitialState() => Store.Update(_ => new BuildHostState(CurrentBuildId: "old"));
    internal void Trial(string phase, BuildCookieBackup? cookies = null) => Store.Update(state => state with { ActiveTrial = new("attempt", "candidate", "old",
        DateTimeOffset.UtcNow, null, null, null, phase, Backup, cookies) });
    internal async Task ReleaseTrialAsync() {
      string switched = Options.StatePath + ".switched";
      for (int i = 0; i < 200 && !File.Exists(switched); i++)
        await Task.Delay(10);
      Assert.True(File.Exists(switched));
      Trial("pending");
      await File.WriteAllTextAsync(Options.StatePath + ".continue", "go");
    }
    internal async Task ReleaseConfirmedAsync() {
      for (int i = 0; i < 500 && Store.Read().ActiveTrial is not null; i++)
        await Task.Delay(10);
      Assert.Null(Store.Read().ActiveTrial);
      await File.WriteAllTextAsync(Options.StatePath + ".confirmed", "go");
    }
    public void Dispose() => Directory.Delete(root, recursive: true);
  }
}
