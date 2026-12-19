using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Server;
using Xunit;
using static Urd.Backend.Tests.Support.HttpTest;

namespace Urd.Backend.Tests.Hosting;

public sealed class ProfileOperationsTests {
  [Fact]
  public async Task SettingsAreVisibleToTheBrowserAndRejectInvalidUpdates() {
    if (!ProfileDiscovery.Supported)
      return;
    using var database = new TemporaryDatabase();
    var options = RunningServer.OptionsFor(database);
    await using var server = new RunningServer(options);
    await server.WaitForReadyAsync();
    using var output = new StringWriter();
    Task<int> Run(params string[] args) => ProfileCommand.RunAsync([.. args, "--data-root", options.DataRoot],
        output, TextWriter.Null);
    Assert.Equal(0, await Run("settings", "set", "alwaysAnimate", "true"));
    Assert.Equal(2, await Run("settings", "set", "alwaysAnimate", "sometimes"));
    Assert.Equal(2, await Run("settings", "set", "compactionTriggerTokenCount", "0"));
    Assert.Equal(2, await Run("settings", "set", "workingDirectory", "relative"));
    Assert.Equal(2, await Run("settings", "set", "lanHostingEnabled", "true"));
    Assert.Equal(0, await Run("settings", "set", "workingDirectory", options.DataRoot));
    JsonElement preferences = await GetJsonAsync(server.Client, "/api/preferences");
    Assert.True(preferences.GetProperty("ui").GetProperty("alwaysAnimate").GetBoolean());
    Assert.Equal(options.DataRoot, preferences.GetProperty("workingDirectory").GetString());
    Assert.Equal(2, await Run("doctor"));
    Assert.Equal(0, await Run("status", "--verbose"));
    Assert.Contains($"\"protocol\":{ProfileDiscovery.Version}", output.ToString(), StringComparison.Ordinal);
    Assert.Contains(JsonSerializer.Serialize(options.DataRoot), output.ToString(), StringComparison.Ordinal);
    output.GetStringBuilder().Clear();
    Assert.Equal(0, await Run("settings"));
    using var settings = JsonDocument.Parse(output.ToString());
    Assert.Equal(options.DataRoot, settings.RootElement.GetProperty("workingDirectory").GetString());
  }

  [Fact]
  public void LogTailOmitsUnknownIncompleteAndSensitiveContent() {
    if (!ProfileDiscovery.Supported)
      return;
    using var database = new TemporaryDatabase();
    string root = Path.GetDirectoryName(database.Path)!;
    Assert.False(ProfileLog.Read(root).Available);
    Assert.False(ProfileLog.Read(root).Omitted);
    var log = new ServerErrorLog(root);
    log.Write("tool-rejected", new { secret = "private" });
    File.Move(Path.Combine(root, "errors.jsonl"), Path.Combine(root, "errors.previous.jsonl"));
    log.Write("private", 1);
    log.Write("provider-warning", "private");
    log.Write("provider-failure", "private");
    string current = Path.Combine(root, "errors.jsonl");
    File.AppendAllText(current, "{\"private\"");
    ProfileLog result = ProfileLog.Read(root);
    Assert.True(result.Omitted);
    Assert.Equal(["tool-rejected", "provider-warning", "provider-failure"], result.Events.Select(row => row.Event));
    Assert.DoesNotContain("private", JsonSerializer.Serialize(result), StringComparison.Ordinal);
    File.WriteAllText(current, new string('x', 70_000) + "\n");
    for (int i = 0; i < 55; i++)
      log.Write("http-exception", i);
    result = ProfileLog.Read(root);
    Assert.True(result.Omitted);
    Assert.Equal(50, result.Events.Count);
    Assert.All(result.Events, row => Assert.Equal("http-exception", row.Event));
    if (OperatingSystem.IsWindows())
      return; // WindowsProfileLeaseTests checks links where creation is permitted.
    File.Delete(current);
    File.CreateSymbolicLink(current, Path.Combine(root, "errors.previous.jsonl"));
    result = ProfileLog.Read(root);
    Assert.True(result.Omitted);
    Assert.Single(result.Events);
  }
}
