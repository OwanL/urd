using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class BuildHostTests {
  [Fact]
  public void StandaloneHandoffSupportsOlderChildrenWithoutAReplayableCommand() {
    using var fixture = new HostFixture();
    var options = fixture.Options with { Standalone = true };
    string executable = Path.Combine(options.BuildsRoot, "selected", "app", "Urd.Server");
    var child = BuildHost.StartInfo(options, executable, "selected", null, null, isWindows: false);
    Assert.True(Guid.TryParseExact(child.Environment["URD_HOST_GENERATION"], "N", out _));
    using var hint = JsonDocument.Parse(child.Environment["URD_HOST_LAUNCH"]!);
    Assert.Equal(new[] { "--host", "--data-root", options.DataRoot, "--state-file", options.StatePath },
        hint.RootElement.GetProperty("Arguments").Deserialize<string[]>());
    Assert.False(child.Environment.ContainsKey("URD_PORTABLE_START"));

    var managed = BuildHost.StartInfo(fixture.Options, executable, "selected", null, null, isWindows: false);
    Assert.False(managed.Environment.ContainsKey("URD_HOST_GENERATION"));
    Assert.False(managed.Environment.ContainsKey("URD_HOST_LAUNCH"));
    Assert.False(managed.Environment.ContainsKey("URD_PORTABLE_START"));
  }

  [Fact]
  public void WindowsSupervisedChildUsesItsProfilePipeWithoutChangingTheSelectedCopyOrOutput() {
    using var fixture = new HostFixture();
    BuildHostOptions options = fixture.Options with { NoTray = false };
    string executable = Path.Combine(options.BuildsRoot, "selected", "app", "Urd.Server.exe");
    var windows = BuildHost.StartInfo(options, executable, "selected", null, null, isWindows: true);
    string[] arguments = windows.ArgumentList.ToArray();
    int pipeIndex = Array.IndexOf(arguments, "--launcher-pipe");
    string expectedName = "urd-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.DataRoot)).ToUpperInvariant())));

    Assert.True(pipeIndex >= 0);
    Assert.Equal(expectedName, arguments[pipeIndex + 1]);
    Assert.Equal(executable, windows.FileName);
    Assert.True(windows.RedirectStandardOutput);
    Assert.DoesNotContain("--no-tray", arguments);

    var otherPlatform = BuildHost.StartInfo(options, executable, "selected", null, null, isWindows: false);
    Assert.DoesNotContain("--launcher-pipe", otherPlatform.ArgumentList);
  }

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
  public async Task InterruptedTrialRestoresDatabaseAndRemovesWal() {
    if (OperatingSystem.IsWindows()) return;
    using var fixture = new HostFixture();
    fixture.Build("old", "exit 0");
    fixture.Build("candidate", "echo candidate-crashed >&2; exit 7");
    fixture.InitialState();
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

  [Fact]
  public async Task MissingCookieBackupFailsClosedBeforeRestoringDatabase() {
    using var fixture = new HostFixture();
    await File.WriteAllTextAsync(fixture.Cookies, "urd-secret-v1:candidate");
    fixture.InitialState();
    fixture.Trial("starting", new BuildCookieBackup(true, fixture.CookieBackup));
    await Assert.ThrowsAsync<FileNotFoundException>(() => BuildHost.RunAsync(fixture.Options));
    Assert.Equal(37, fixture.DatabaseVersion());
    Assert.Equal("urd-secret-v1:candidate", await File.ReadAllTextAsync(fixture.Cookies));
    Assert.NotNull(fixture.Store.Read().ActiveTrial);
  }

  [Fact]
  public async Task InterruptedTrialRejectsDatabaseBackupOutsideHostBackupDirectory() {
    using var fixture = new HostFixture();
    string externalBackup = Path.Combine(fixture.Options.DataRoot, "not-a-host-backup.sqlite");
    await File.WriteAllTextAsync(externalBackup, "must remain untouched");
    fixture.InitialState();
    fixture.Trial("starting");
    BuildTrialState trial = fixture.Store.Read().ActiveTrial!;
    fixture.Store.Update(state => state with { ActiveTrial = trial with { DbBackupPath = externalBackup } });

    await Assert.ThrowsAsync<InvalidOperationException>(() => BuildHost.RunAsync(fixture.Options));
    Assert.Equal("must remain untouched", await File.ReadAllTextAsync(externalBackup));
    Assert.Equal(37, fixture.DatabaseVersion());
    Assert.NotNull(fixture.Store.Read().ActiveTrial);
  }

  [Theory]
  [InlineData("")]
  [InlineData("not a SQLite database")]
  public async Task InvalidBackupHeaderLeavesCurrentProfileAndTrialIntact(string contents) {
    using var fixture = new HostFixture();
    fixture.InitialState();
    fixture.Trial("starting");
    await File.WriteAllTextAsync(fixture.Backup, contents);
    await Assert.ThrowsAnyAsync<IOException>(() => BuildHost.RunAsync(fixture.Options));
    Assert.Equal(37, fixture.DatabaseVersion());
    Assert.NotNull(fixture.Store.Read().ActiveTrial);
    Assert.True(File.Exists(fixture.Backup));
  }

  [Fact]
  public async Task TruncatedBackupWithIntactHeaderLeavesCurrentProfileAndTrialIntact() {
    using var fixture = new HostFixture();
    fixture.InitialState();
    fixture.Trial("starting");
    using (FileStream backup = File.OpenWrite(fixture.Backup))
      backup.SetLength(backup.Length / 2); // The fixture has two pages. Lose the table but keep the header page.

    await Assert.ThrowsAnyAsync<IOException>(() => BuildHost.RunAsync(fixture.Options));
    Assert.Equal(37, fixture.DatabaseVersion());
    Assert.NotNull(fixture.Store.Read().ActiveTrial);
    Assert.True(File.Exists(fixture.Backup));
  }

  [Fact]
  public async Task InterruptedTrialRejectsDirectoryDatabaseBackup() {
    using var fixture = new HostFixture();
    fixture.InitialState();
    fixture.Trial("starting");
    File.Delete(fixture.Backup);
    Directory.CreateDirectory(fixture.Backup);

    // Windows denies opening a directory as a file before we can inspect its attributes.
    Type rejection = OperatingSystem.IsWindows() ? typeof(UnauthorizedAccessException) : typeof(IOException);
    await Assert.ThrowsAsync(rejection, () => BuildHost.RunAsync(fixture.Options));
    Assert.True(Directory.Exists(fixture.Backup));
    Assert.Equal(37, fixture.DatabaseVersion());
    Assert.NotNull(fixture.Store.Read().ActiveTrial);
  }

  [Fact]
  public async Task InterruptedTrialRejectsDatabaseBackupSymlink() {
    if (OperatingSystem.IsWindows()) return;
    using var fixture = new HostFixture();
    string externalFile = Path.Combine(fixture.Options.DataRoot, "must-not-be-read");
    await File.WriteAllTextAsync(externalFile, "external");
    fixture.InitialState();
    fixture.Trial("starting");
    File.Delete(fixture.Backup);
    File.CreateSymbolicLink(fixture.Backup, externalFile);

    await Assert.ThrowsAsync<IOException>(() => BuildHost.RunAsync(fixture.Options));
    Assert.Equal("external", await File.ReadAllTextAsync(externalFile));
    Assert.Equal(37, fixture.DatabaseVersion());
    Assert.NotNull(fixture.Store.Read().ActiveTrial);
  }

  [Fact]
  public async Task InterruptedTrialRejectsCookieBackupSymlinkBeforeRestoringDatabase() {
    if (OperatingSystem.IsWindows()) return;
    using var fixture = new HostFixture();
    string externalFile = Path.Combine(fixture.Options.DataRoot, "must-not-read-cookies");
    await File.WriteAllTextAsync(externalFile, "external cookies");
    fixture.InitialState();
    fixture.Trial("starting", new BuildCookieBackup(true, fixture.CookieBackup));
    File.CreateSymbolicLink(fixture.CookieBackup, externalFile);

    await Assert.ThrowsAsync<IOException>(() => BuildHost.RunAsync(fixture.Options));
    Assert.Equal("external cookies", await File.ReadAllTextAsync(externalFile));
    Assert.Equal(37, fixture.DatabaseVersion());
    Assert.NotNull(fixture.Store.Read().ActiveTrial);
  }

  [Fact]
  public async Task InterruptedTrialRestoresCookieSidecarAndDeletesBackup() {
    using var fixture = new HostFixture();
    await File.WriteAllTextAsync(fixture.Cookies, "urd-secret-v1:candidate");
    await File.WriteAllTextAsync(fixture.CookieBackup, "[{\"name\":\"sid\",\"value\":\"prior\"}]");
    fixture.InitialState();
    fixture.Trial("starting", new BuildCookieBackup(true, fixture.CookieBackup));
    // Recovery precedes the launch loop, even if the supervisor is already stopping.
    await BuildHost.RunAsync(fixture.Options, new CancellationToken(canceled: true));
    Assert.Equal(36, fixture.DatabaseVersion());
    Assert.Equal("[{\"name\":\"sid\",\"value\":\"prior\"}]", await File.ReadAllTextAsync(fixture.Cookies));
    Assert.False(File.Exists(fixture.Backup));
    Assert.False(File.Exists(fixture.CookieBackup));
  }

  private sealed class HostFixture : IDisposable {
    private readonly string root = Path.Combine(Path.GetTempPath(), "urd-host-test-" + Guid.NewGuid().ToString("N"));
    internal string AttemptId { get; } = Guid.NewGuid().ToString("N");
    internal string Backup => BuildHostRestore.DatabaseBackupPath(Options.DataRoot, AttemptId);
    internal string CookieBackup => BuildHostRestore.CookieBackupPath(Backup);
    internal string Database => Path.Combine(root, "profile", "urd.sqlite");
    internal string Cookies => Path.Combine(root, "profile", BuildHostRestore.CookieFileName);
    internal BuildHostOptions Options => new(Path.Combine(root, "profile"), 0, Path.Combine(root, "builds"), null,
        Path.Combine(root, "profile", "host-state.json"), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3), true, null);
    internal BuildHostStateStore Store => new(Options.StatePath);

    internal HostFixture() {
      Directory.CreateDirectory(Options.DataRoot);
      Directory.CreateDirectory(Path.GetDirectoryName(Backup)!);
      CreateDatabase(Database, 37);
      File.WriteAllText(Database + "-wal", "candidate wal");
      File.WriteAllText(Database + "-shm", "candidate shm");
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

    internal void Build(string id, string script) {
      string app = Path.Combine(Options.BuildsRoot, id, "app");
      Directory.CreateDirectory(Path.Combine(app, "wwwroot"));
      File.WriteAllText(Path.Combine(app, "wwwroot", "index.html"), "ok");
      string executable = Path.Combine(app, "Urd.Server");
      File.WriteAllText(executable, "#!/bin/sh\n" + script + "\n");
      if (!OperatingSystem.IsWindows())
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    internal void InitialState() => Store.Update(_ => new BuildHostState(CurrentBuildId: "old"));
    internal void Trial(string phase, BuildCookieBackup? cookies = null) {
      if (!File.Exists(Backup))
        CreateDatabase(Backup, 36);
      Store.Update(state => state with { ActiveTrial = new(AttemptId, "candidate", "old",
          DateTimeOffset.UtcNow, null, null, null, phase, Backup, cookies) });
    }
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
