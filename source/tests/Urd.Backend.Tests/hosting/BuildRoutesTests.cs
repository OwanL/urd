using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Urd.Backend.Tests.Support;
using Urd.Core.Storage;
using Urd.Server;
using Xunit;
using static Urd.Backend.Tests.Support.HttpTest;

namespace Urd.Backend.Tests.Hosting;

public sealed class BuildRoutesTests {
  [Fact]
  public async Task UnsupervisedStatusAndPrivateAdmission() {
    using var database = new TemporaryDatabase();
    await using var server = new RunningServer(RunningServer.OptionsFor(database));
    await server.WaitForReadyAsync();
    await AssertStatusAsync(server.Client, HttpMethod.Get, "/api/builds", HttpStatusCode.Forbidden, marker: false);
    JsonElement status = await GetJsonAsync(server.Client, "/api/builds");
    Assert.False(status.GetProperty("supervised").GetBoolean());
    Assert.Equal("idle", status.GetProperty("buildJob").GetProperty("state").GetString());
    JsonElement rejected = await ReadJsonAsync<JsonElement>(server.Client, HttpMethod.Post, "/api/builds/switch",
        JsonBody("{\"buildId\":\"other\"}"), HttpStatusCode.BadRequest);
    Assert.NotNull(rejected.GetProperty("error").GetString());
    JsonElement malformed = await ReadJsonAsync<JsonElement>(server.Client, HttpMethod.Post, "/api/builds/confirm",
        JsonBody("{\"unexpected\":true}"), HttpStatusCode.BadRequest);
    Assert.NotNull(malformed.GetProperty("error").GetString());
  }

  [Fact]
  public async Task EnabledLanAdmissionStillRequiresBrowserMarker() {
    var access = new LanAccess();
    access.Replace([IPAddress.Parse("192.168.1.3")]);
    bool reached = false;
    var gate = new LocalBrowserGate(_ => { reached = true; return Task.CompletedTask; },
        () => new Uri("http://127.0.0.1:1234"), access);
    var context = new DefaultHttpContext();
    context.Request.Path = "/api/builds";
    context.Request.Host = new HostString("192.168.1.3", 1234);
    context.Connection.RemoteIpAddress = IPAddress.Parse("192.168.1.4");
    await gate.InvokeAsync(context);
    Assert.Equal(403, context.Response.StatusCode);
    Assert.False(reached);
    context.Response.StatusCode = 200;
    context.Request.Headers["X-Urd-Client"] = "browser";
    await gate.InvokeAsync(context);
    Assert.True(reached);
  }

  [Fact]
  public async Task ConfirmRequiresEmptyBodyThenPromotesTrialAndDeletesBackups() {
    using var fixture = new Fixture();
    fixture.AddBuild("old");
    fixture.AddBuild("new");
    BuildTrialState trial = fixture.Trial(DateTimeOffset.UtcNow.AddMinutes(1));
    string cookieBackupPath = BuildHostRestore.CookieBackupPath(trial.DbBackupPath);
    trial = trial with { CookieBackup = new BuildCookieBackup(true, cookieBackupPath) };
    fixture.Store.Update(_ => new("old", null, trial));
    await File.WriteAllTextAsync(trial.DbBackupPath, "backup");
    await File.WriteAllTextAsync(cookieBackupPath, "cookies");
    await using var management = fixture.Management();
    await using WebApplication app = await StartAsync(management);
    using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
    JsonElement invalid = await ReadJsonAsync<JsonElement>(client, HttpMethod.Post, "/api/builds/confirm",
        JsonBody("{\"extra\":1}"), HttpStatusCode.BadRequest);
    Assert.NotNull(invalid.GetProperty("error").GetString());
    BuildsStatus status = await management.StatusAsync();
    Assert.Equal("new", status.CurrentBuildId);
    Assert.Equal("new", Assert.Single(status.Builds, build => build.IsCurrent).BuildId);
    Assert.Equal("old", Assert.Single(status.Builds, build => build.IsPrevious).BuildId);
    Assert.Equal("old", fixture.Store.Read().CurrentBuildId);
    Assert.Equal(trial.ReadyAtUtc, management.ReadCurrentBuildReadyAt());

    JsonElement confirmed = await ReadJsonAsync<JsonElement>(client, HttpMethod.Post, "/api/builds/confirm", JsonBody("{}"));
    Assert.Equal("new", confirmed.GetProperty("currentBuildId").GetString());
    Assert.Equal("promoted", confirmed.GetProperty("lastOutcome").GetProperty("status").GetString());
    BuildHostState state = fixture.Store.Read();
    Assert.Equal("new", state.CurrentBuildId);
    Assert.Equal(trial.ReadyAtUtc, state.CurrentBuildReadyAtUtc);
    Assert.Equal(trial.ReadyAtUtc, management.ReadCurrentBuildReadyAt());
    Assert.Equal("old", state.PreviousBuildId);
    Assert.Null(state.ActiveTrial);
    Assert.Equal("promoted", state.LastOutcome?.Status);
    Assert.False(File.Exists(trial.DbBackupPath));
    Assert.False(File.Exists(cookieBackupPath));
    Assert.Equal(409, StatusCode(await management.ConfirmAsync()));
  }

  [Theory]
  [InlineData("database")]
  [InlineData("cookies")]
  public async Task ConfirmDoesNotDeleteDamagedBackupPaths(string damagedPath) {
    using var fixture = new Fixture();
    fixture.AddBuild("old");
    fixture.AddBuild("new");
    BuildTrialState trial = fixture.Trial(DateTimeOffset.UtcNow.AddMinutes(1));
    string external = System.IO.Path.Combine(fixture.Root, "not-a-host-backup");
    await File.WriteAllTextAsync(external, "must remain untouched");
    if (damagedPath == "database")
      trial = trial with { DbBackupPath = external };
    else
      trial = trial with { CookieBackup = new BuildCookieBackup(true, external) };
    fixture.Store.Update(_ => new("old", null, trial));
    if (damagedPath == "cookies")
      await File.WriteAllTextAsync(trial.DbBackupPath, "database backup");
    await using var management = fixture.Management();

    Assert.Equal(200, StatusCode(await management.ConfirmAsync()));
    Assert.Equal("must remain untouched", await File.ReadAllTextAsync(external));
    if (damagedPath == "cookies")
      Assert.True(File.Exists(trial.DbBackupPath));
  }

  [Theory]
  [InlineData(BuildHostProtocol.AwaitingConfirmation, -60)]
  [InlineData(BuildHostProtocol.RollingBack, 60)]
  [InlineData(BuildHostProtocol.Starting, 60)]
  public async Task OnlyReadyUnexpiredTrialsPermitUserDecisions(string phase, int deadlineSeconds) {
    using var fixture = new Fixture();
    BuildTrialState trial = fixture.Trial(DateTimeOffset.UtcNow.AddSeconds(deadlineSeconds)) with { Phase = phase };
    fixture.Store.Update(_ => new("old", null, trial));
    await using var management = fixture.Management();
    Assert.Equal(409, StatusCode(await management.ConfirmAsync()));
    Assert.Equal(409, StatusCode(management.Rollback()));
    Assert.Equal(trial, fixture.Store.Read().ActiveTrial);
    Assert.False(fixture.ShutdownRequested);
  }

  [Fact]
  public async Task RollbackPersistsBeforeRequestingShutdown() {
    using var fixture = new Fixture();
    fixture.Store.Update(_ => new("old", null, fixture.Trial(DateTimeOffset.UtcNow.AddMinutes(1))));
    await using var management = fixture.Management();
    Assert.Equal(202, StatusCode(management.Rollback()));
    Assert.True(fixture.ShutdownRequested);
    Assert.Equal(BuildHostProtocol.RollingBack, fixture.Store.Read().ActiveTrial?.Phase);
    Assert.Equal(409, StatusCode(await management.ConfirmAsync()));
  }

  [Fact]
  public async Task SwitchRejectsInvalidAndCurrentBuilds() {
    using var fixture = new Fixture();
    fixture.Store.Update(_ => new("new"));
    await using var management = fixture.Management();
    Assert.Equal(400, StatusCode(management.Switch("../escape")));
    Assert.Equal(400, StatusCode(management.Switch("new")));
    Assert.False(fixture.ShutdownRequested);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task SwitchPublishesTrialOnlyAfterDatabaseAndCookieBackup(bool hasCookies) {
    using var fixture = new Fixture();
    fixture.AddBuild("candidate");
    fixture.Store.Update(_ => new("new"));
    byte[] raw = "urd-secret-v1:sample-payload"u8.ToArray();
    if (hasCookies)
      await File.WriteAllBytesAsync(fixture.CookiePath, raw);
    await using var management = fixture.Management();
    Assert.Equal(202, StatusCode(management.Switch("candidate")));
    Assert.True(fixture.ShutdownRequested);
    Assert.Null(fixture.Store.Read().ActiveTrial);
    using var store = UrdStore.Open(fixture.DatabasePath);
    Assert.Equal(BuildHostProtocol.SwitchRequestedExitCode, management.FinishShutdown(store));
    BuildTrialState trial = Assert.IsType<BuildTrialState>(fixture.Store.Read().ActiveTrial);
    Assert.Equal("candidate", trial.CandidateBuildId);
    Assert.Equal("new", trial.PreviousBuildId);
    Assert.Equal(BuildHostProtocol.Pending, trial.Phase);
    Assert.True(File.Exists(trial.DbBackupPath));
    if (!hasCookies) {
      Assert.Equal(new BuildCookieBackup(false, null), trial.CookieBackup);
      return;
    }
    Assert.NotNull(trial.CookieBackup);
    Assert.True(trial.CookieBackup.Existed);
    Assert.NotNull(trial.CookieBackup.BackupPath);
    Assert.Equal(raw, await File.ReadAllBytesAsync(trial.CookieBackup.BackupPath));
    if (!OperatingSystem.IsWindows())
      Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(trial.CookieBackup.BackupPath));
  }

  [Fact]
  public async Task DeleteRequiresBrowserMarkerAndReturnsUpdatedCatalog() {
    using var fixture = new Fixture();
    fixture.Store.Update(_ => new("new", "old"));
    fixture.AddBuild("new");
    fixture.AddBuild("old");
    fixture.AddBuild("host");
    if (!OperatingSystem.IsWindows())
      Directory.CreateSymbolicLink(System.IO.Path.Combine(fixture.BuildDirectory("old"), "linked-build"), fixture.BuildDirectory("new"));
    Directory.SetLastWriteTimeUtc(fixture.BuildDirectory("old"), DateTime.UtcNow.AddHours(1));
    Directory.SetLastWriteTimeUtc(fixture.BuildDirectory("host"), DateTime.UnixEpoch);
    await using var management = fixture.Management();
    await using WebApplication app = await StartAsync(management);
    using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
    await AssertStatusAsync(client, HttpMethod.Post, "/api/builds/delete", HttpStatusCode.Forbidden,
        JsonBody("{\"buildId\":\"old\"}"), marker: false);
    await AssertStatusAsync(client, HttpMethod.Post, "/api/builds/delete", HttpStatusCode.BadRequest, JsonBody("{}"));
    BuildsStatus before = await management.StatusAsync();
    Assert.Equal("old", Assert.Single(before.Builds, build => build.CanDelete).BuildId);
    Assert.Equal("old", Assert.Single(before.Builds, build => build.IsLatest).BuildId);

    var deleted = await ReadJsonAsync<BuildsStatus>(client, HttpMethod.Post, "/api/builds/delete", JsonBody("{\"buildId\":\"old\"}"));
    BuildEntry[] entries = deleted.Builds.ToArray();
    Assert.Equal(new[] { "new", "host" }, entries.Select(entry => entry.BuildId));
    Assert.True(entries[0].IsLatest);
    Assert.False(Directory.Exists(fixture.BuildDirectory("old")));
  }

  [Fact]
  public async Task DeleteProtectsCurrentHostAndRejectsNonCatalogPaths() {
    using var fixture = new Fixture();
    fixture.Store.Update(_ => new("new"));
    fixture.AddBuild("new");
    fixture.AddBuild("host");
    fixture.AddBuild("candidate");
    fixture.AddBuild("with-data");
    string profile = Directory.CreateDirectory(System.IO.Path.Combine(fixture.BuildDirectory("with-data"), "profile")).FullName;
    Directory.CreateDirectory(fixture.BuildDirectory("unrelated"));
    if (!OperatingSystem.IsWindows())
      Directory.CreateSymbolicLink(fixture.BuildDirectory("link"), fixture.BuildDirectory("candidate"));
    await using var management = fixture.Management(profile);

    Assert.Equal(409, StatusCode(await management.DeleteAsync("new")));
    Assert.Equal(409, StatusCode(await management.DeleteAsync("host")));
    Assert.Equal(409, StatusCode(await management.DeleteAsync("with-data")));
    Assert.Equal(404, StatusCode(await management.DeleteAsync("../candidate")));
    Assert.Equal(404, StatusCode(await management.DeleteAsync("unrelated")));
    Assert.Equal(404, StatusCode(await management.DeleteAsync("link")));
    foreach (string id in new[] { "new", "host", "with-data", "candidate", "unrelated" })
      Assert.True(Directory.Exists(fixture.BuildDirectory(id)));
  }

  [Fact]
  public async Task DeleteDoesNotRaceBuildsOrTrials() {
    using var fixture = new Fixture();
    fixture.Store.Update(_ => new("new"));
    fixture.AddBuild("old");
    await using var management = fixture.Management();
    await using var otherRunner = new BuildRunner(fixture.Root, "");
    using (FileStream? lease = otherRunner.TryAcquireLease()) {
      Assert.NotNull(lease);
      Assert.Equal(409, StatusCode(await management.DeleteAsync("old")));
    }
    fixture.Store.Update(_ => new("old", null, fixture.Trial(DateTimeOffset.UtcNow.AddMinutes(1))));
    Assert.Equal(409, StatusCode(await management.DeleteAsync("old")));
    Assert.True(Directory.Exists(fixture.BuildDirectory("old")));
  }

  private static async Task<WebApplication> StartAsync(BuildManagement management) {
    WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    WebApplication app = builder.Build();
    Uri? origin = null;
    app.Use(next => new LocalBrowserGate(next, () => origin).InvokeAsync);
    app.MapBuildRoutes(management);
    await app.StartAsync();
    origin = new Uri(app.Urls.Single());
    return app;
  }

  private static int? StatusCode(IResult result) => ((IStatusCodeHttpResult)result).StatusCode;

  private sealed class Fixture : IDisposable {
    private readonly string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "urd-build-routes-" + Guid.NewGuid().ToString("N"));
    internal string Root => root;
    internal string BuildDirectory(string id) => System.IO.Path.Combine(root, id);
    internal bool ShutdownRequested { get; private set; }
    internal BuildHostStateStore Store { get; }
    internal string DatabasePath => System.IO.Path.Combine(root, "urd.sqlite");
    internal string CookiePath => System.IO.Path.Combine(root, BuildHostRestore.CookieFileName);
    private const string AttemptId = "0123456789abcdef0123456789abcdef";

    internal void AddBuild(string id) {
      string app = System.IO.Path.Combine(BuildDirectory(id), "app");
      Directory.CreateDirectory(System.IO.Path.Combine(app, "wwwroot"));
      File.WriteAllText(System.IO.Path.Combine(app, "wwwroot", "index.html"), "");
      string server = System.IO.Path.Combine(app, OperatingSystem.IsWindows() ? "Urd.Server.exe" : "Urd.Server");
      File.WriteAllText(server, "");
      if (!OperatingSystem.IsWindows())
        File.SetUnixFileMode(server, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    internal Fixture() {
      Directory.CreateDirectory(root);
      Store = new BuildHostStateStore(System.IO.Path.Combine(root, "state.json"));
      Directory.CreateDirectory(System.IO.Path.Combine(root, "host-backups"));
    }

    internal BuildTrialState Trial(DateTimeOffset deadline) => new(AttemptId, "new", "old", DateTimeOffset.UtcNow,
        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, deadline, BuildHostProtocol.AwaitingConfirmation,
        BuildHostRestore.DatabaseBackupPath(root, AttemptId));

    internal BuildManagement Management(string? dataRoot = null) => new(dataRoot ?? root, () => Task.FromResult(0), () => ShutdownRequested = true,
        System.IO.Path.Combine(root, "state.json"), root, null, "new", AttemptId, "host");

    public void Dispose() => Directory.Delete(root, recursive: true);
  }
}
