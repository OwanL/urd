using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Core.Preferences;
using Urd.Core.Providers;
using Urd.Server;
using Xunit;
using static Urd.Backend.Tests.Support.HttpTest;

namespace Urd.Backend.Tests.Hosting;

public sealed class SettingsCommandTests {
  [Fact]
  public async Task ScalarSettingsKeepTheirNamesAndSeparateSavedDirectoryFromFallback() {
    if (!ProfileDiscovery.Supported)
      return;
    using var database = new TemporaryDatabase();
    ServerOptions options = RunningServer.OptionsFor(database);
    await using var server = new RunningServer(options);
    await server.WaitForReadyAsync();

    var initial = await RunAsync(options, "settings");
    Assert.Equal(0, initial.ExitCode);
    using (JsonDocument settings = JsonDocument.Parse(initial.Output)) {
      Assert.Null(settings.RootElement.GetProperty("savedWorkingDirectory").GetString());
      Assert.False(string.IsNullOrWhiteSpace(settings.RootElement.GetProperty("workingDirectory").GetString()));
      Assert.Equal(UserPreferences.DefaultMaxSubagentDepth,
          settings.RootElement.GetProperty("maxSubagentDepth").GetInt32());
      Assert.Equal("small", settings.RootElement.GetProperty("modelChoices")
          .GetProperty("tools").GetProperty("bucket").GetString());
    }

    string workspace = Path.Combine(options.DataRoot, "workspace");
    Directory.CreateDirectory(workspace);
    Assert.Equal(0, (await RunAsync(options, "settings", "set", "alwaysAnimate", "true")).ExitCode);
    Assert.Equal(0, (await RunAsync(options, "settings", "set", "attentionSounds", "false")).ExitCode);
    Assert.Equal(0, (await RunAsync(options, "settings", "set", "compactionTriggerTokenCount", "12000")).ExitCode);
    Assert.Equal(0, (await RunAsync(options, "settings", "set", "maxSubagentDepth", "2")).ExitCode);
    Assert.Equal(0, (await RunAsync(options, "settings", "set", "workingDirectory", workspace)).ExitCode);

    var updated = await RunAsync(options, "settings");
    Assert.Equal(0, updated.ExitCode);
    using (JsonDocument settings = JsonDocument.Parse(updated.Output)) {
      JsonElement values = settings.RootElement;
      Assert.True(values.GetProperty("alwaysAnimate").GetBoolean());
      Assert.False(values.GetProperty("attentionSounds").GetBoolean());
      Assert.Equal(12000, values.GetProperty("compactionTriggerTokenCount").GetInt32());
      Assert.Equal(2, values.GetProperty("maxSubagentDepth").GetInt32());
      Assert.Equal(workspace, values.GetProperty("workingDirectory").GetString());
      Assert.Equal(workspace, values.GetProperty("savedWorkingDirectory").GetString());
    }

    Assert.Equal(2, (await RunAsync(options, "settings", "set", "workingDirectory", "relative")).ExitCode);
    Assert.Equal(2, (await RunAsync(options, "settings", "set", "maxSubagentDepth", "-1")).ExitCode);
    Assert.Equal(2, (await RunAsync(options, "settings", "set", "lanHostingEnabled", "true")).ExitCode);
    Assert.Equal(0, (await RunAsync(options, "settings", "set", "compactionTriggerTokenCount", "default", "--expected", "12000")).ExitCode);
    Assert.Equal(1, (await RunAsync(options, "settings", "set", "maxSubagentDepth", "3")).ExitCode);
    await AssertStatusAsync(server.Client, HttpMethod.Post, "/api/preferences/subagent-depth", HttpStatusCode.Conflict,
        JsonContent.Create(new { maxSubagentDepth = 1, expected = UserPreferences.DefaultMaxSubagentDepth }));
    await AssertStatusAsync(server.Client, HttpMethod.Post, "/api/preferences/subagent-depth", HttpStatusCode.OK,
        JsonContent.Create(new { maxSubagentDepth = 1, expected = 2 }));
    Assert.Equal(1, (await RunAsync(options, "settings", "set", "alwaysAnimate", "false", "--expected", "false")).ExitCode);
    Assert.Equal(0, (await RunAsync(options, "settings", "set", "workingDirectory", "default", "--expected", workspace)).ExitCode);
    var reset = await RunAsync(options, "settings");
    using JsonDocument resetSettings = JsonDocument.Parse(reset.Output);
    Assert.Null(resetSettings.RootElement.GetProperty("savedWorkingDirectory").GetString());
    Assert.False(string.IsNullOrWhiteSpace(resetSettings.RootElement.GetProperty("workingDirectory").GetString()));
  }

  [Fact]
  public async Task BrowserAndCliRejectStaleReplacementsButNotUnrelatedChanges() {
    if (!ProfileDiscovery.Supported)
      return;
    using var database = new TemporaryDatabase();
    var options = RunningServer.OptionsFor(database);
    await using var server = new RunningServer(options);
    await server.WaitForReadyAsync();
    var folder = new { workingDirectory = options.DataRoot, expected = (string?)null };
    const string directory = "/api/preferences/working-directory";
    await AssertStatusAsync(server.Client, HttpMethod.Post, directory, HttpStatusCode.OK, JsonContent.Create(folder));
    var stale = await RunAsync(options, "settings", "set", "workingDirectory", "default");
    Assert.Equal(1, stale.ExitCode);
    Assert.Contains("changed", stale.Error, StringComparison.OrdinalIgnoreCase);
    var snapshot = await GetJsonAsync(server.Client, "/api/preferences");
    Assert.Equal(options.DataRoot, snapshot.GetProperty("savedWorkingDirectory").GetString());
    var prior = snapshot.GetProperty("modelChoices").GetProperty("tools");
    string edit = JsonSerializer.Serialize(new { expected = prior, choice = new { bucket = "medium", connectionId = (Guid?)null, modelId = (string?)null } });
    var choice = new[] { "settings", "model-choice", "tools" };
    Assert.Equal(0, (await RunAsync(options, choice, edit)).ExitCode);
    Assert.Equal(1, (await RunAsync(options, choice, edit)).ExitCode);
    Assert.Equal(2, (await RunAsync(options, choice, JsonSerializer.Serialize(new { choice = prior }))).ExitCode);
    Assert.Equal(2, (await RunAsync(options, choice, JsonSerializer.Serialize(new { choice = prior, expected = (object?)null }))).ExitCode);
    const string modelChoice = "/api/preferences/model-choice";
    await AssertStatusAsync(server.Client, HttpMethod.Post, modelChoice, HttpStatusCode.BadRequest,
        JsonContent.Create(new { purpose = "tools", choice = prior }));
    await AssertStatusAsync(server.Client, HttpMethod.Post, modelChoice, HttpStatusCode.BadRequest,
        JsonContent.Create(new { purpose = "tools", choice = prior, expected = (object?)null }));
    await AssertStatusAsync(server.Client, HttpMethod.Post, modelChoice, HttpStatusCode.Conflict,
        JsonContent.Create(new { purpose = "tools", expected = prior, choice = prior }));
    Assert.Equal(0, (await RunAsync(options, "settings", "set", "workingDirectory", "default", "--expected", options.DataRoot)).ExitCode);
    await AssertStatusAsync(server.Client, HttpMethod.Post, directory, HttpStatusCode.Conflict,
        JsonContent.Create(new { workingDirectory = options.DataRoot, expected = options.DataRoot }));
    Assert.Null((await GetJsonAsync(server.Client, "/api/preferences")).GetProperty("savedWorkingDirectory").GetString());
  }

  [Fact]
  public async Task OnlyOneConcurrentReplacementOfTheSameValueSucceeds() {
    if (!ProfileDiscovery.Supported)
      return;
    using var database = new TemporaryDatabase();
    var options = RunningServer.OptionsFor(database);
    await using var server = new RunningServer(options);
    await server.WaitForReadyAsync();
    var cli = RunAsync(options, "settings", "set", "maxSubagentDepth", "6", "--expected", "4");
    using var browser = await RequestAsync(server.Client, HttpMethod.Post, "/api/preferences/subagent-depth",
        JsonContent.Create(new { maxSubagentDepth = 2, expected = 4 }));
    bool browserWon = browser.StatusCode == HttpStatusCode.OK;
    Assert.True(browserWon || browser.StatusCode == HttpStatusCode.Conflict);
    Assert.Equal(browserWon ? 1 : 0, (await cli).ExitCode);
    JsonElement current = await GetJsonAsync(server.Client, "/api/preferences");
    Assert.Equal(browserWon ? 2 : 6, current.GetProperty("maxSubagentDepth").GetInt32());
  }

  [Fact]
  public async Task ModelChoicesAndBucketOrderAreReadableAndEditable() {
    if (!ProfileDiscovery.Supported)
      return;
    using var database = new TemporaryDatabase();
    ServerOptions options = RunningServer.OptionsFor(database);
    await using var server = new RunningServer(options);
    await server.WaitForReadyAsync();
    Guid connectionId = Guid.NewGuid();

    string Choose(ModelChoice choice) => JsonSerializer.Serialize(new { expected = ModelChoice.ForBucket(ModelBucket.Small), choice },
        ProfileOperations.Json);
    string medium = Choose(ModelChoice.ForBucket(ModelBucket.Medium));
    Assert.Equal(0, (await RunAsync(options, ["settings", "model-choice", "tools"], medium)).ExitCode);
    Assert.Equal(0, (await RunAsync(options, ["settings", "model-choice", "instructions"],
        Choose(ModelChoice.ForModel(connectionId, "instruction-model")))).ExitCode);
    Assert.Equal(2, (await RunAsync(options, ["settings", "model-choice", "0"], medium)).ExitCode);
    string ordered = $$"""
      [
        {"connectionId":"{{connectionId}}","modelId":"first-model","reasoningEffort":null},
        {"connectionId":"{{connectionId}}","modelId":"second-model","reasoningEffort":null}
      ]
      """;
    string edit = $$"""{"expected":[],"models":{{ordered}} }""";
    Assert.Equal(0, (await RunAsync(options, ["settings", "bucket", "large"], edit)).ExitCode);
    Assert.Equal(1, (await RunAsync(options, ["settings", "bucket", "large"], """{"expected":[],"models":[]}""")).ExitCode);
    Assert.Equal(2, (await RunAsync(options, ["settings", "bucket", "large"], """{"models":[]}""")).ExitCode);
    Assert.Equal(2, (await RunAsync(options, ["settings", "bucket", "large"], """{"expected":null,"models":[]}""")).ExitCode);

    var read = await RunAsync(options, "settings");
    Assert.Equal(0, read.ExitCode);
    using JsonDocument settings = JsonDocument.Parse(read.Output);
    JsonElement choices = settings.RootElement.GetProperty("modelChoices");
    Assert.Equal("medium", choices.GetProperty("tools").GetProperty("bucket").GetString());
    Assert.Equal(connectionId, choices.GetProperty("instructions").GetProperty("connectionId").GetGuid());
    Assert.Equal("instruction-model", choices.GetProperty("instructions").GetProperty("modelId").GetString());
    JsonElement large = choices.GetProperty("large");
    Assert.Equal("first-model", large[0].GetProperty("modelId").GetString());
    Assert.Equal("second-model", large[1].GetProperty("modelId").GetString());
  }

  [Fact]
  public async Task SourcePreviewAndSelectionUseSavedRulesAndOnboardingUsesExistingChecks() {
    if (!ProfileDiscovery.Supported)
      return;
    using var database = new TemporaryDatabase();
    ServerOptions options = RunningServer.OptionsFor(database);
    var handler = new ScriptedOpenAIHandler("""
        {"object":"list","data":[{"id":"local-model","object":"model","created":1700000000,"owned_by":"fixture"}]}
        """, "application/json");
    await using var server = new RunningServer(options,
        createProviders: (store, callback) => new ProviderManager(store, callback, handler));
    await server.WaitForReadyAsync();
    string workspace = Path.Combine(options.DataRoot, "workspace");
    Directory.CreateDirectory(workspace);
    await File.WriteAllTextAsync(Path.Combine(workspace, "AGENTS.md"), "Use the project conventions.");

    var status = await RunAsync(options, "onboarding", "status");
    Assert.Equal(0, status.ExitCode);
    using (JsonDocument checks = JsonDocument.Parse(status.Output)) {
      Assert.True(checks.RootElement.GetProperty("required").GetBoolean());
      Assert.False(checks.RootElement.GetProperty("workingDirectoryConfigured").GetBoolean());
    }
    Assert.Equal(2, (await RunAsync(options, "onboarding", "complete")).ExitCode);

    Assert.Equal(0, (await RunAsync(options, "settings", "set", "workingDirectory", workspace)).ExitCode);
    Assert.Equal(0, (await RunAsync(options, "settings", "sources", "select", workspace, "directory", "false")).ExitCode);
    Assert.Equal(0, (await RunAsync(options, "settings", "sources", "filename", "AGENTS.md", "true")).ExitCode);

    var sources = await RunAsync(options, "settings", "sources");
    Assert.Equal(0, sources.ExitCode);
    using (JsonDocument preview = JsonDocument.Parse(sources.Output)) {
      JsonElement root = preview.RootElement;
      Assert.Equal(workspace, root.GetProperty("workingDirectory").GetString());
      Assert.Contains(workspace, root.GetProperty("rules").GetProperty("instructions").EnumerateArray()
          .Select(value => value.GetString()));
      Assert.Contains(workspace, root.GetProperty("rules").GetProperty("skills").EnumerateArray()
          .Select(value => value.GetString()));
      Assert.Contains("AGENTS.md", root.GetProperty("rules").GetProperty("filenames").EnumerateArray()
          .Select(value => value.GetString()));
    }

    using var previous = JsonDocument.Parse(sources.Output);
    var expected = previous.RootElement.GetProperty("rules");
    string replacement = JsonSerializer.Serialize(new { expected, paths = Array.Empty<string>(), filenames = Array.Empty<string>() });
    string[] ignore = ["settings", "sources", "ignore"];
    Assert.Equal(0, (await RunAsync(options, [.. ignore, "skills"], replacement)).ExitCode);
    Assert.Equal(0, (await RunAsync(options, [.. ignore, "instructions"], replacement)).ExitCode);
    Assert.Equal(1, (await RunAsync(options, [.. ignore, "instructions"], replacement)).ExitCode);
    Assert.Equal(1, (await RunAsync(options, [.. ignore, "skills"], replacement)).ExitCode);

    var candidate = await RunAsync(options, ["settings", "sources", "preview", "instructions"],
        """{"paths":[],"filenames":["CLAUDE.md"],"includes":[]}""");
    Assert.Equal(0, candidate.ExitCode);
    using JsonDocument candidatePreview = JsonDocument.Parse(candidate.Output);
    Assert.Equal(workspace, candidatePreview.RootElement.GetProperty("workingDirectory").GetString());
    Assert.True(candidatePreview.RootElement.GetProperty("filenames").GetArrayLength() > 0);

    var provider = await RunAsync(options, "providers", "add", "ollama");
    Assert.Equal(0, provider.ExitCode);
    using JsonDocument connection = JsonDocument.Parse(provider.Output);
    string id = connection.RootElement.GetProperty("id").GetString()!;
    var refresh = await RunAsync(options, "providers", "refresh", id);
    Assert.Equal(0, refresh.ExitCode);
    using var started = JsonDocument.Parse(refresh.Output);
    JsonElement result = await ProviderCommandTests.WaitForRefreshAsync(options.DataRoot, started.RootElement.GetProperty("operationId").GetGuid());
    Assert.Equal("completed", result.GetProperty("status").GetString());
    Assert.Contains(handler.Requests, request => request.Uri.AbsolutePath == "/v1/models");
    string modelInput = $$"""{"expected":[],"models":[{"connectionId":"{{id}}","modelId":"local-model"}]}""";
    foreach (string bucket in new[] { "small", "medium", "large" })
      Assert.Equal(0, (await RunAsync(options, ["settings", "bucket", bucket], modelInput)).ExitCode);

    var ready = await RunAsync(options, "onboarding", "status");
    Assert.Equal(0, ready.ExitCode);
    using (JsonDocument checks = JsonDocument.Parse(ready.Output)) {
      Assert.True(checks.RootElement.GetProperty("required").GetBoolean());
      Assert.True(checks.RootElement.GetProperty("providerConfigured").GetBoolean());
      Assert.True(checks.RootElement.GetProperty("bucketsConfigured").GetBoolean());
      Assert.True(checks.RootElement.GetProperty("workingDirectoryConfigured").GetBoolean());
    }
    var completed = await RunAsync(options, "onboarding", "complete");
    Assert.Equal(0, completed.ExitCode);
    using JsonDocument completeStatus = JsonDocument.Parse(completed.Output);
    Assert.False(completeStatus.RootElement.GetProperty("required").GetBoolean());
  }

  private static Task<(int ExitCode, string Output, string Error)> RunAsync(ServerOptions options,
      params string[] args) => RunAsync(options, args, null);

  private static async Task<(int ExitCode, string Output, string Error)> RunAsync(ServerOptions options,
      string[] args, string? jsonInput) {
    using var output = new StringWriter();
    using var error = new StringWriter();
    using var input = jsonInput is null ? null : new StringReader(jsonInput);
    int exitCode = await ProfileCommand.RunAsync([.. args, "--data-root", options.DataRoot], output, error, input: input);
    return (exitCode, output.ToString().Trim(), error.ToString());
  }
}
