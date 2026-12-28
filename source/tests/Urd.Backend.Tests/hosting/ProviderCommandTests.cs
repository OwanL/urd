using System.Net;
using System.Text;
using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Core.Providers;
using Urd.Server;
using Xunit;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Hosting;

public sealed class ProviderCommandTests {
  private const string Secret = "synthetic-provider-secret-do-not-return";

  [Fact]
  public async Task KeyRequiresReviewedBindingAndNeverAppearsInOutput() {
    if (!ProfileDiscovery.Supported)
      return;
    using var database = new TemporaryDatabase();
    var options = RunningServer.OptionsFor(database);
    await using var server = new RunningServer(options);
    await server.WaitForReadyAsync();
    string root = options.DataRoot;
    JsonElement ollama = await Run(root, ["add", "ollama"]);
    string id = ollama.GetProperty("id").GetString()!;
    Assert.Equal("http://127.0.0.1:11434/v1/", ollama.GetProperty("endpoint").GetString());
    Assert.Equal("openAIChatCompletions", ollama.GetProperty("api").GetString());
    Assert.Equal("none", ollama.GetProperty("authentication").GetString());

    const string endpoint = "https://fixture.invalid/v1/";
    const string api = "openAIResponses";
    string edit = JsonSerializer.Serialize(new { expected = ollama, settings = new { name = "Fixture", endpoint, api, authentication = "apiKey" } });
    await Run(root, ["configure", id], edit);
    await Run(root, ["set-key", id, "https://old.invalid/", api], Secret, fails: true);
    await Run(root, ["set-key", id, endpoint, "openAIChatCompletions"], Secret, fails: true);
    Assert.False((await Run(root, ["inspect", id])).GetProperty("credentials").GetProperty("hasCredentials").GetBoolean());
    Assert.True((await Run(root, ["set-key", id, endpoint, api], Secret)).GetProperty("hasCredentials").GetBoolean());
    string stale = JsonSerializer.Serialize(new { expected = ollama, settings = new { name = "Old", endpoint, api, authentication = "none" } });
    await Run(root, ["configure", id], stale, fails: true);
    await Run(root, ["rename", id, "Wrong", "Ollama"], fails: true);
    JsonElement current = await Run(root, ["inspect", id]);
    Assert.Equal("Fixture", current.GetProperty("connection").GetProperty("name").GetString());
    Assert.True(current.GetProperty("credentials").GetProperty("hasCredentials").GetBoolean());
    Assert.True((await Run(root, ["disconnect", id])).GetProperty("localCredentialsCleared").GetBoolean());
    await Run(root, ["remove", id]);
    Assert.Empty((await Run(root, ["list"])).EnumerateArray());
  }

  [Fact]
  public async Task OpenCodeGoPresetReadsUsageOnlyForItsOwnBinding() {
    if (!ProfileDiscovery.Supported) return;
    using var database = new TemporaryDatabase();
    var options = RunningServer.OptionsFor(database);
    var handler = new ScriptedOpenAIHandler("""
        {"usage":{
          "rolling":{"status":"ok","percent":12,"resetsAt":"2026-11-21T15:00:00Z"},
          "weekly":{"status":"rate-limited","percent":100,"resetsAt":"2026-11-23T00:00:00Z"},
          "monthly":{"status":"ok","percent":50,"resetsAt":"2026-12-01T00:00:00Z"}
        }}
        """, "application/json");
    await using var server = new RunningServer(options,
        createProviders: (store, callback) => new ProviderManager(store, callback, handler));
    await server.WaitForReadyAsync();
    string root = options.DataRoot;
    var oauth = await Run(root, ["add", "opencode-go-oauth"]);
    Assert.Equal("openCodeGo", oauth.GetProperty("route").GetString());
    Assert.Equal("oAuth", oauth.GetProperty("authentication").GetString());
    var go = await Run(root, ["add", "opencode-go"]);
    string id = go.GetProperty("id").GetString()!;
    const string endpoint = "https://opencode.ai/inference/go/openai/v1/";
    Assert.Equal(endpoint, go.GetProperty("endpoint").GetString());
    Assert.Equal(endpoint, oauth.GetProperty("endpoint").GetString());
    await Run(root, ["set-key", oauth.GetProperty("id").GetString()!, endpoint, "openAIChatCompletions"], Secret, fails: true);
    Assert.Equal("OpenCode Go", go.GetProperty("name").GetString());
    Assert.Equal("custom", go.GetProperty("route").GetString());
    Assert.Equal("apiKey", go.GetProperty("authentication").GetString());
    await Run(root, ["set-key", id, endpoint, "openAIChatCompletions"], Secret);
    var usage = await Run(root, ["go-usage", id]);
    Assert.Equal(12, usage.GetProperty("rolling").GetProperty("percent").GetInt32());
    Assert.Equal("rate-limited", usage.GetProperty("weekly").GetProperty("status").GetString());
    Assert.Equal(12, usage.GetProperty("monthly").GetProperty("resetsAt").GetDateTimeOffset().Month);
    var other = await Run(root, ["add", "ollama"]);
    await Run(root, ["go-usage", other.GetProperty("id").GetString()!], fails: true);
    var request = Assert.Single(handler.Requests);
    Assert.Equal(new Uri("https://opencode.ai/inference/go/v1/usage"), request.Uri);
    Assert.Equal("Bearer " + Secret, request.Authorization);
  }

  [Fact]
  public async Task OnlyExplicitRefreshFetchesModelsAndOnlyCurrentSuggestionsApply() {
    if (!ProfileDiscovery.Supported)
      return;
    using var database = new TemporaryDatabase();
    var options = RunningServer.OptionsFor(database);
    var handler = new ScriptedOpenAIHandler("""
        {"object":"list","data":[
          {"id":"gpt-9-luna","object":"model","created":1700000000,"owned_by":"fixture"},
          {"id":"gpt-10-luna","object":"model","created":1700000000,"owned_by":"fixture"}]}
        """, "application/json");
    await using var server = new RunningServer(options,
        createProviders: (store, callback) => new ProviderManager(store, callback, handler));
    await server.WaitForReadyAsync();
    string root = options.DataRoot;
    JsonElement connection = await Run(root, ["add-custom"], """
        {"name":"Fixture","api":"openAIResponses","endpoint":"https://fixture.invalid/v1/","authentication":"none"}
        """);
    string id = connection.GetProperty("id").GetString()!;
    Assert.Empty((await Run(root, ["models", id])).GetProperty("models").EnumerateArray());
    Assert.Empty(handler.Requests);
    JsonElement started = await Run(root, ["refresh", id]);
    Guid operationId = started.GetProperty("operationId").GetGuid();
    Assert.Equal(id, started.GetProperty("connectionId").GetString());
    Assert.Equal("completed", (await WaitForRefreshAsync(root, operationId)).GetProperty("status").GetString());

    JsonElement page = await Run(root, ["models", id, "--limit", "1"]);
    Assert.Equal(2, page.GetProperty("total").GetInt32());
    JsonElement next = await Run(root, ["models", id, "--offset", "1"]);
    Assert.NotEqual(Assert.Single(page.GetProperty("models").EnumerateArray()).GetProperty("id").GetString(),
        Assert.Single(next.GetProperty("models").EnumerateArray()).GetProperty("id").GetString());

    JsonElement proposal = await Run(root, ["suggestions", id]);
    await Run(root, ["rename", id, "Renamed", "Fixture"]);
    await Run(root, ["confirm", id], proposal.GetRawText(), fails: true);
    JsonElement revised = await Run(root, ["suggestions", id]);
    await Run(root, ["confirm", id], revised.GetRawText());
    await Run(root, ["confirm", id], revised.GetRawText(), fails: true);
    JsonElement bucket = Assert.Single((await Run(root, ["inspect", id])).GetProperty("buckets").EnumerateArray());
    Assert.Equal("gpt-10-luna", bucket.GetProperty("modelId").GetString());
    Assert.Single(handler.Requests);
  }

  [Fact]
  public async Task RefreshReturnsPromptlyStatusDoesNotTriggerWorkAndStartsShareAnOperation() {
    if (!ProfileDiscovery.Supported)
      return;
    using var database = new TemporaryDatabase();
    var options = RunningServer.OptionsFor(database);
    var release = Signal();
    var handler = HoldModels(release.Task);
    await using var server = new RunningServer(options,
        createProviders: (store, callback) => new ProviderManager(store, callback, handler));
    await server.WaitForReadyAsync();
    string root = options.DataRoot;
    JsonElement connection = await Run(root, ["add-custom"], """
        {"name":"Fixture","api":"openAIResponses","endpoint":"https://fixture.invalid/v1/","authentication":"none"}
        """);
    string id = connection.GetProperty("id").GetString()!;
    await Run(root, ["refresh-status", Guid.NewGuid().ToString("D")], fails: true);
    Assert.Empty(handler.Requests);

    try {
      JsonElement started = await Run(root, ["refresh", id]).WaitAsync(TimeSpan.FromSeconds(3));
      Guid operationId = started.GetProperty("operationId").GetGuid();
      Assert.Equal(id, started.GetProperty("connectionId").GetString());
      Assert.False(started.TryGetProperty("status", out _));
      Assert.False(started.TryGetProperty("reason", out _));
      await WaitUntilAsync(() => handler.Requests.Count > 0);
      Assert.Single(handler.Requests);

      JsonElement status = await Run(root, ["refresh-status", operationId.ToString("D")]);
      Assert.Equal("running", status.GetProperty("status").GetString());
      JsonElement repeatedStatus = await Run(root, ["refresh-status", operationId.ToString("D")]);
      Assert.Equal("running", repeatedStatus.GetProperty("status").GetString());
      Assert.Single(handler.Requests);

      JsonElement joined = await Run(root, ["refresh", id]);
      Assert.Equal(operationId, joined.GetProperty("operationId").GetGuid());
      Assert.Equal(id, joined.GetProperty("connectionId").GetString());
      Assert.Single(handler.Requests);

      release.TrySetResult();
      JsonElement completed = await WaitForRefreshAsync(root, operationId);
      Assert.Equal("completed", completed.GetProperty("status").GetString());
      JsonElement models = await Run(root, ["models", id]);
      Assert.Equal(1, models.GetProperty("total").GetInt32());
      Assert.Single(handler.Requests);
    } finally {
      release.TrySetResult();
    }
  }

  [Fact]
  public async Task RefreshFailureReportsOnlyASanitizedReason() {
    if (!ProfileDiscovery.Supported)
      return;
    using var database = new TemporaryDatabase();
    var options = RunningServer.OptionsFor(database);
    var handler = new ScriptedOpenAIHandler("""
        {"error":{"message":"Synthetic provider private error details"}}
        """, "application/json", HttpStatusCode.InternalServerError);
    await using var server = new RunningServer(options,
        createProviders: (store, callback) => new ProviderManager(store, callback, handler));
    await server.WaitForReadyAsync();
    string root = options.DataRoot;
    JsonElement connection = await Run(root, ["add-custom"], """
        {"name":"Fixture","api":"openAIResponses","endpoint":"https://fixture.invalid/v1/","authentication":"none"}
        """);

    JsonElement started = await Run(root, ["refresh", connection.GetProperty("id").GetString()!]);
    JsonElement failed = await WaitForRefreshAsync(root, started.GetProperty("operationId").GetGuid());
    Assert.Equal("failed", failed.GetProperty("status").GetString());
    Assert.False(string.IsNullOrWhiteSpace(failed.GetProperty("reason").GetString()));
    Assert.DoesNotContain("Synthetic provider private error details", failed.GetRawText(), StringComparison.Ordinal);
    Assert.Single(handler.Requests);
  }

  [Fact]
  public async Task RemovingConnectionInvalidatesActiveRefreshStatus() {
    if (!ProfileDiscovery.Supported)
      return;
    using var database = new TemporaryDatabase();
    var options = RunningServer.OptionsFor(database);
    var release = Signal();
    var handler = HoldModels(release.Task);
    await using var server = new RunningServer(options,
        createProviders: (store, callback) => new ProviderManager(store, callback, handler));
    await server.WaitForReadyAsync();
    string root = options.DataRoot;
    JsonElement connection = await Run(root, ["add-custom"], """
        {"name":"Fixture","api":"openAIResponses","endpoint":"https://fixture.invalid/v1/","authentication":"none"}
        """);
    string id = connection.GetProperty("id").GetString()!;
    try {
      JsonElement started = await Run(root, ["refresh", id]);
      Guid operationId = started.GetProperty("operationId").GetGuid();
      await WaitUntilAsync(() => handler.Requests.Count > 0);
      await Run(root, ["remove", id]);

      JsonElement status = await Run(root, ["refresh-status", operationId.ToString("D")]);
      Assert.Equal("failed", status.GetProperty("status").GetString());
      Assert.Equal(nameof(ProviderFailure.ConnectionChanged), status.GetProperty("reason").GetString());
    } finally {
      release.TrySetResult();
    }
  }

  [Fact]
  public async Task OnlySignInHandoffPrintsTheUserCodeAndUrl() {
    if (!ProfileDiscovery.Supported)
      return;
    using var database = new TemporaryDatabase();
    var options = RunningServer.OptionsFor(database);
    var handler = new ScriptedOpenAIHandler($$"""
        {"device_code":"{{Secret}}","user_code":"ABCD-EFGH","verification_uri":"https://github.com/login/device",
        "expires_in":600,"interval":60}
        """, "application/json");
    await using var server = new RunningServer(options,
        createProviders: (store, callback) => new ProviderManager(store, callback, handler));
    await server.WaitForReadyAsync();
    string root = options.DataRoot;
    JsonElement connection = await Run(root, ["add", "github-copilot"]);
    JsonElement handoff = await Run(root, ["sign-in", connection.GetProperty("id").GetString()!]);
    Assert.Equal("ABCD-EFGH", handoff.GetProperty("userCode").GetString());
    Assert.Equal("https://github.com/login/device", handoff.GetProperty("authorizationUrl").GetString());
    string attempt = handoff.GetProperty("id").GetString()!;
    Assert.Equal("pending", (await Run(root, ["sign-in-status", attempt])).GetProperty("status").GetString());
    Assert.Equal("cancelled", (await Run(root, ["sign-in-cancel", attempt])).GetProperty("status").GetString());
    Assert.Single(handler.Requests);
  }

  internal static async Task<JsonElement> WaitForRefreshAsync(string root, Guid operationId) {
    JsonElement status = default;
    await WaitUntilAsync(async () => {
      status = await Run(root, ["refresh-status", operationId.ToString("D")]);
      return status.GetProperty("status").GetString() != "running";
    });
    return status;
  }

  private static async Task<JsonElement> Run(string root, string[] args, string? stdin = null, bool fails = false) {
    using var input = new StringReader(stdin ?? "");
    using var output = new StringWriter();
    using var error = new StringWriter();
    int exit = await ProfileCommand.RunAsync(["providers", .. args, "--data-root", root], output, error, input: input);
    string combined = output.ToString() + error;
    Assert.DoesNotContain(Secret, combined, StringComparison.Ordinal);
    if (args[0] != "sign-in") {
      Assert.DoesNotContain("ABCD-EFGH", combined, StringComparison.Ordinal);
      Assert.DoesNotContain("github.com/login/device", combined, StringComparison.Ordinal);
    }
    if (fails) {
      Assert.NotEqual(0, exit);
      return default;
    }
    Assert.Equal(0, exit);
    return string.IsNullOrWhiteSpace(output.ToString()) ? default : JsonSerializer.Deserialize<JsonElement>(output.ToString());
  }

  private static ControlledProviderHandler HoldModels(Task release) => new(async (request, token) => {
    await release.WaitAsync(token);
    return new HttpResponseMessage(HttpStatusCode.OK) {
      RequestMessage = request,
      Content = new StringContent("""
          {"object":"list","data":[{"id":"gpt-9-luna","object":"model","created":1700000000,"owned_by":"fixture"}]}
          """, Encoding.UTF8, "application/json")
    };
  });
}
