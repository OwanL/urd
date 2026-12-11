using System.Net;
using System.Net.Http.Json;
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
    using HttpResponseMessage denied = await RequestAsync(server.Client, HttpMethod.Get, "/api/builds", marker: false);
    Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    using HttpResponseMessage response = await RequestAsync(server.Client, HttpMethod.Get, "/api/builds");
    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    AssertPrivateResponse(response);
    JsonElement status = await response.Content.ReadFromJsonAsync<JsonElement>();
    Assert.False(status.GetProperty("supervised").GetBoolean());
    Assert.Equal("idle", status.GetProperty("buildJob").GetProperty("state").GetString());
    using HttpResponseMessage rejected = await RequestAsync(server.Client, HttpMethod.Post, "/api/builds/switch",
        JsonBody("{\"buildId\":\"other\"}"));
    Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
    Assert.NotNull((await rejected.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
    using HttpResponseMessage malformed = await RequestAsync(server.Client, HttpMethod.Post, "/api/builds/confirm",
        JsonBody("{\"unexpected\":true}"));
    Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
    Assert.NotNull((await malformed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
  }

  [Fact]
  public async Task ConfirmHttpRequiresEmptyBodyAndPromotesTrial() {
    using var fixture = new Fixture();
    fixture.Store.Update(_ => new("old", null, fixture.Trial(DateTimeOffset.UtcNow.AddMinutes(1))));
    await using var management = fixture.Management();
    await using WebApplication app = await StartAsync(management);
    using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
    using HttpResponseMessage invalid = await RequestAsync(client, HttpMethod.Post, "/api/builds/confirm", JsonBody("{\"extra\":1}"));
    Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    using HttpResponseMessage confirmed = await RequestAsync(client, HttpMethod.Post, "/api/builds/confirm", JsonBody("{}"));
    Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
    JsonElement status = await confirmed.Content.ReadFromJsonAsync<JsonElement>();
    Assert.Equal("new", status.GetProperty("currentBuildId").GetString());
    Assert.Equal("promoted", status.GetProperty("lastOutcome").GetProperty("status").GetString());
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
  public async Task StatusReportsRunningCandidateBeforePromotion() {
    using var fixture = new Fixture();
    fixture.AddBuild("old");
    fixture.AddBuild("new");
    fixture.Store.Update(_ => new("old", null, fixture.Trial(DateTimeOffset.UtcNow.AddMinutes(1))));
    await using var management = fixture.Management();

    BuildsStatus status = await management.StatusAsync();
    Assert.Equal("new", status.CurrentBuildId);
    Assert.Equal("new", Assert.Single(status.Builds, build => build.IsCurrent).BuildId);
    Assert.Equal("old", Assert.Single(status.Builds, build => build.IsPrevious).BuildId);
    Assert.Equal("old", fixture.Store.Read().CurrentBuildId);
  }

  [Fact]
  public async Task ConfirmCommitsAndDeletesBackup() {
    using var fixture = new Fixture();
    BuildTrialState trial = fixture.Trial(DateTimeOffset.UtcNow.AddMinutes(1));
    string cookieBackupPath = BuildHostRestore.CookieBackupPath(trial.DbBackupPath);
    trial = trial with { CookieBackup = new BuildCookieBackup(true, cookieBackupPath) };
    fixture.Store.Update(_ => new("old", null, trial));
    await File.WriteAllTextAsync(trial.DbBackupPath, "backup");
    await File.WriteAllTextAsync(cookieBackupPath, "cookies");
    await using var management = fixture.Management();
    Assert.Equal(200, StatusCode(await management.ConfirmAsync()));
    BuildHostState state = fixture.Store.Read();
    Assert.Equal("new", state.CurrentBuildId);
    Assert.Equal("old", state.PreviousBuildId);
    Assert.Null(state.ActiveTrial);
    Assert.Equal("promoted", state.LastOutcome?.Status);
    Assert.False(File.Exists(trial.DbBackupPath));
    Assert.False(File.Exists(cookieBackupPath));
    Assert.Equal(409, StatusCode(await management.ConfirmAsync()));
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

  [Fact]
  public async Task SwitchPublishesTrialOnlyAfterBackup() {
    using var fixture = new Fixture();
    fixture.AddBuild("candidate");
    fixture.Store.Update(_ => new("new"));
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
    Assert.Equal(new BuildCookieBackup(false, null), trial.CookieBackup);
  }

  [Fact]
  public async Task SwitchCapturesExistingCookieSidecarWithOwnerOnlyPermissions() {
    using var fixture = new Fixture();
    fixture.AddBuild("candidate");
    fixture.Store.Update(_ => new("new"));
    byte[] raw = "urd-secret-v1:sample-payload"u8.ToArray();
    await File.WriteAllBytesAsync(fixture.CookiePath, raw);
    await using var management = fixture.Management();
    Assert.Equal(202, StatusCode(management.Switch("candidate")));
    using var store = UrdStore.Open(fixture.DatabasePath);
    Assert.Equal(BuildHostProtocol.SwitchRequestedExitCode, management.FinishShutdown(store));
    BuildTrialState trial = Assert.IsType<BuildTrialState>(fixture.Store.Read().ActiveTrial);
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
    using HttpResponseMessage denied = await RequestAsync(client, HttpMethod.Post, "/api/builds/delete",
        JsonBody("{\"buildId\":\"old\"}"), marker: false);
    Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    using HttpResponseMessage invalid = await RequestAsync(client, HttpMethod.Post, "/api/builds/delete", JsonBody("{}"));
    Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    BuildsStatus before = await management.StatusAsync();
    Assert.Equal("old", Assert.Single(before.Builds, build => build.CanDelete).BuildId);
    Assert.Equal("old", Assert.Single(before.Builds, build => build.IsLatest).BuildId);

    using HttpResponseMessage deleted = await RequestAsync(client, HttpMethod.Post, "/api/builds/delete", JsonBody("{\"buildId\":\"old\"}"));
    Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
    AssertPrivateResponse(deleted);
    BuildEntry[] entries = (await deleted.Content.ReadFromJsonAsync<BuildsStatus>())!.Builds.ToArray();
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
    }

    internal BuildTrialState Trial(DateTimeOffset deadline) => new("attempt", "new", "old", DateTimeOffset.UtcNow,
        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, deadline, BuildHostProtocol.AwaitingConfirmation,
        System.IO.Path.Combine(root, "backup.sqlite"));

    internal BuildManagement Management(string? dataRoot = null) => new(dataRoot ?? root, () => Task.FromResult(0), () => ShutdownRequested = true,
        System.IO.Path.Combine(root, "state.json"), root, null, "new", "attempt", "host");

    public void Dispose() => Directory.Delete(root, recursive: true);
  }
}
