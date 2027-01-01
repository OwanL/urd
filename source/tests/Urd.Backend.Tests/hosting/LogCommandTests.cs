using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Core.Tools;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class LogCommandTests {
  [Fact]
  public async Task BrowserSoftwareRenderingIsRecognisedWithoutReadingPrivateDetails() {
    if (!ProfileDiscovery.Supported)
      return;
    using var database = new TemporaryDatabase();
    string root = Path.GetDirectoryName(database.Path)!;
    var log = new ServerErrorLog(root);
    var diagnostics = new ResponseDiagnostics(log.Write);
    JsonElement info = JsonSerializer.SerializeToElement(new {
      commandLine = "private", gpu = new { auxAttributes = new { glRenderer = "SwiftShader private" } }
    });
    diagnostics.Report(Assert.IsType<BrowserSoftwareRendering>(BrowserGraphics.Fallback(info)));
    await diagnostics.DrainAsync();
    string line = await File.ReadAllTextAsync(Path.Combine(root, "errors.jsonl"));
    Assert.DoesNotContain("private", line);
    Assert.Contains("\"webGL\":true", line);
    ProfileLog result = ProfileLog.Read(root);
    Assert.False(result.Incomplete);
    Assert.Equal("browser-software-rendering", Assert.Single(result.Events).Event);
  }

  [Fact]
  public void FiltersBothRotationsBeforeLimitingAndSortsQueuedEventsByTimestamp() {
    if (!ProfileDiscovery.Supported)
      return;
    using var database = new TemporaryDatabase();
    string root = Path.GetDirectoryName(database.Path)!;
    var log = new ServerErrorLog(root);
    DateTimeOffset start = DateTimeOffset.UnixEpoch;
    log.Write("provider-failure", "private", start.AddMinutes(59));
    log.Write("http-exception", new string('x', 70_000), start.AddSeconds(-1));
    File.Move(Path.Combine(root, "errors.jsonl"), Path.Combine(root, "errors.previous.jsonl"));
    for (int minute = 0; minute < 59; minute++)
      log.Write("provider-warning", minute, start.AddMinutes(minute));
    log.Write("http-exception", 1, start.AddHours(1));

    var window = new LogWindow(start, start.AddHours(1));
    ProfileLog result = ProfileLog.Read(root, window);
    Assert.True(result.Available);
    Assert.True(result.Omitted);
    Assert.False(result.Incomplete);
    Assert.Equal(60, result.Total);
    Assert.Equal(59, result.Counts["provider-warning"]);
    Assert.Equal(1, result.Counts["provider-failure"]);
    Assert.DoesNotContain("http-exception", result.Counts.Keys);
    Assert.Equal(Enumerable.Range(10, 50).Select(i => start.AddMinutes(i)), result.Events.Select(e => e.Timestamp));
    Assert.Equal(start.AddSeconds(-1), result.OldestAvailable);

    ProfileLog summary = ProfileLog.Read(root, window, summary: true);
    Assert.False(summary.Omitted);
    Assert.Equal(result.Counts, summary.Counts);
    Assert.Empty(summary.Events);
  }

  [Fact]
  public async Task VerifiedProfileResolvesBuildStartupAndExplicitRangesWithoutReturningDetails() {
    if (!ProfileDiscovery.Supported)
      return;
    using var profile = new TemporaryDatabase();
    string root = Path.GetDirectoryName(profile.Path)!;
    string state = Path.Combine(root, "host-state.json");
    DateTimeOffset ready = new(2020, 1, 2, 0, 0, 0, TimeSpan.Zero);
    new BuildHostStateStore(state).Update(_ => new("current", CurrentBuildReadyAtUtc: ready));
    var log = new ServerErrorLog(root);
    log.Write("http-exception", "private", ready.AddDays(-1));
    log.Write("tool-rejected", "private", ready);
    log.Write("provider-recovery", "private", DateTimeOffset.UtcNow);
    using var lease = ProfileLease.Acquire(Path.Combine(root, "urd.lock"));
    using var store = TestStore.Open(profile);
    using var secrets = new ProfileSecrets(TestProfileSecrets.Protector);
    await using var builds = new BuildManagement(root, () => Task.FromResult(0), () => Assert.Fail(),
        state, root, null, "current", null, null);
    var operations = new ProfileOperations(root, () => Assert.Fail(),
        new DiagnosticCommands(root, new Uri("http://127.0.0.1:12345"), builds, store, secrets));
    await using var listener = ProfileDiscovery.Listen(root, lease, 12345, operations, CancellationToken.None);

    JsonElement all = await Read();
    Assert.Equal(3, all.GetProperty("total").GetInt32());
    JsonElement build = await Read("--since", "build");
    Assert.Equal(ready, build.GetProperty("since").GetDateTimeOffset());
    Assert.Equal(2, build.GetProperty("total").GetInt32());
    JsonElement lifetime = await Read("--since", "lifetime", "--summary");
    Assert.Equal(1, lifetime.GetProperty("total").GetInt32());
    Assert.Equal(1, lifetime.GetProperty("counts").GetProperty("provider-recovery").GetInt32());
    Assert.Equal(JsonValueKind.Null, lifetime.GetProperty("events").ValueKind);
    JsonElement range = await Read("--since", "24h", "--until", "2020-01-02T13:00+13:00");
    Assert.Equal(ready.AddDays(-1), range.GetProperty("since").GetDateTimeOffset());
    Assert.Equal(ready, range.GetProperty("until").GetDateTimeOffset());
    Assert.Equal(1, range.GetProperty("total").GetInt32());
    JsonElement empty = await Read("--since", "2019-01-01T00:00Z", "--until", "2019-02-01T00:00Z");
    Assert.True(empty.GetProperty("available").GetBoolean());
    Assert.Equal(0, empty.GetProperty("total").GetInt32());
    using var error = new StringWriter();
    Assert.Equal(2, await ProfileCommand.RunAsync(["logs", "--since", "private", "--data-root", root], TextWriter.Null, error));
    Assert.DoesNotContain("private", error.ToString(), StringComparison.Ordinal);

    async Task<JsonElement> Read(params string[] options) {
      using var output = new StringWriter();
      using var error = new StringWriter();
      int exit = await ProfileCommand.RunAsync(["logs", .. options, "--data-root", root], output, error);
      Assert.True(exit == 0, error.ToString());
      Assert.DoesNotContain("private", output.ToString(), StringComparison.Ordinal);
      return JsonSerializer.Deserialize<JsonElement>(output.ToString());
    }
  }
}
