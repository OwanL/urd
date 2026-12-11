using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Urd.Backend.Tests.Support;
using Urd.Core.Providers;
using Urd.Core.Storage;
using Urd.Core.Usage;
using Xunit;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Providers;

public sealed class GitHubCopilotProviderTests {
  private const string ClientId = "fixture-client";
  private const string AccessToken = "synthetic-copilot-access";
  private const string Catalog = """
      {"data":[
        {"id":"fixture-responses","name":"Responses","model_picker_enabled":true,"supported_endpoints":["/responses","/chat/completions"],
          "capabilities":{"limits":{"max_context_window_tokens":32768,"max_output_tokens":8192},"supports":{"tool_calls":false,"reasoning_effort":["low","high"]}},
          "billing":{"token_prices":{"default":{"max_prompt_tokens":16384}}}},
        {"id":"fixture-chat","model_picker_enabled":true,"supported_endpoints":["/chat/completions"]},
        {"id":"fixture-messages","vendor":"Anthropic","model_picker_enabled":true,"supported_endpoints":["/chat/completions","/v1/messages"]},
        {"id":"hidden","model_picker_enabled":false,"supported_endpoints":["/responses"]},
        {"id":"disabled","model_picker_enabled":true,"supported_endpoints":["/responses"],"policy":{"state":"disabled"}},
        {"id":"unsupported","model_picker_enabled":true,"supported_endpoints":["/future"]}
      ]}
      """;

  [Theory]
  [InlineData("fixture-responses", LlmApi.OpenAIResponses, "/responses")]
  [InlineData("fixture-chat", LlmApi.OpenAIChatCompletions, "/chat/completions")]
  [InlineData("fixture-messages", LlmApi.AnthropicMessages, "/v1/messages")]
  public async Task DiscoversSelectableModelsAndStreamsUsingTheirFrozenApi(string model, LlmApi api, string path) {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestProfileSecrets.Open(database.Path);
    int inferenceRequests = 0;
    var handler = new ControlledProviderHandler((request, _) => {
      Assert.Equal("api.individual.githubcopilot.com", request.RequestUri!.Host);
      Assert.Equal($"Bearer {AccessToken}", request.Headers.Authorization?.ToString());
      AssertCopilotHeaders(request);
      if (request.Method == HttpMethod.Get) {
        Assert.Equal("/models", request.RequestUri.AbsolutePath);
        return Task.FromResult(Reply(Catalog, "application/json"));
      }
      Assert.Equal(path, request.RequestUri.AbsolutePath);
      Assert.Equal("user", Assert.Single(request.Headers.GetValues("X-Initiator")));
      if (Interlocked.Increment(ref inferenceRequests) == 2)
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) {
          RequestMessage = request,
          Content = new StringContent("{}", Encoding.UTF8, "application/json")
        });
      return Task.FromResult(Reply(api switch {
        LlmApi.OpenAIResponses => ProviderModelStreams.Responses(model: model),
        LlmApi.OpenAIChatCompletions => ProviderModelStreams.ChatText("hello", model),
        LlmApi.AnthropicMessages => AnthropicStream,
        _ => throw new InvalidOperationException($"Unexpected fixture protocol: {api}")
      }, "text/event-stream", request));
    });
    var manager = new ProviderManager(store, () => new Uri("http://localhost/auth/callback"), handler,
        copilotClientId: ClientId, retryClock: new ImmediateRetryClock());
    try {
      ProviderConnection connection = await manager.AddGitHubCopilotAsync("GitHub Copilot");
      store.Providers.SetCredentials(connection.Id, 0, new(ClientId, "42", "octocat"),
          new(null, AccessToken, "synthetic-github-access", null, DateTimeOffset.UtcNow.AddHours(1), []));

      ProviderModelCatalog catalog = await manager.RefreshModelCatalogAsync(connection.Id).WaitAsync(TestTimeout);
      Assert.Collection(catalog.Models,
          item => {
            Assert.Equal("fixture-responses", item.Id);
            Assert.Equal(LlmApi.OpenAIResponses, item.Api);
            Assert.Equal(16384, item.ContextWindow);
            Assert.Equal(8192, item.MaxOutputTokens);
            Assert.Equal(new[] { "low", "high" }, item.ReasoningEfforts);
            Assert.Equal(ModelFamily.Other, item.Family);
          },
          item => Assert.Equal(LlmApi.OpenAIChatCompletions, item.Api),
          item => {
            Assert.Equal(LlmApi.AnthropicMessages, item.Api);
            Assert.Equal(ModelFamily.Anthropic, item.Family);
          });
      Assert.Equal(catalog.Models.Select(item => (item.Id, item.Api)),
          (await manager.GetModelCatalogAsync(connection.Id)).Models.Select(item => (item.Id, item.Api)));
      Assert.Equal(LlmApi.OpenAIResponses, (await manager.GetAsync(connection.Id)).Api);

      using IChatClient client = manager.CreateChatClient(connection, api);
      List<ChatResponseUpdate> updates = await ReadAsync(client, model).WaitAsync(TestTimeout);
      Assert.Equal("hello", string.Concat(updates.SelectMany(update => update.Contents.OfType<TextContent>()).Select(text => text.Text)));
      Assert.Equal(ChatFinishReason.Stop, updates[^1].FinishReason);

      using IChatClient stale = manager.CreateChatClient(connection,
          api == LlmApi.OpenAIResponses ? LlmApi.OpenAIChatCompletions : LlmApi.OpenAIResponses);
      var changed = await Assert.ThrowsAsync<ProviderOperationException>(() => ReadAsync(stale, model).WaitAsync(TestTimeout));
      Assert.Equal(ProviderFailure.ConnectionChanged, changed.Failure);
      Assert.Equal(2, handler.Requests.Count);

      ProviderModelTestResult diagnostic = await manager.TestModelAsync(connection.Id, model).WaitAsync(TestTimeout);
      Assert.Equal("hello", diagnostic.Text);
      Assert.False(diagnostic.Truncated);
      if (api == LlmApi.AnthropicMessages) {
        Assert.Equal(3, diagnostic.Usage?.InputTokens);
        Assert.Equal(2, diagnostic.Usage?.OutputTokens);
      }
      Assert.Equal(4, handler.Requests.Count);
      Assert.Equal(handler.Requests[2], handler.Requests[3]);

      ProviderDisconnectResult disconnected = await manager.DisconnectAsync(connection.Id).WaitAsync(TestTimeout);
      Assert.True(disconnected.LocalCredentialsCleared);
      Assert.Null(disconnected.RemoteRevocationConfirmed);
      Assert.Empty((await manager.GetModelCatalogAsync(connection.Id)).Models);
      Assert.Equal(4, handler.Requests.Count);
    } finally {
      await manager.ShutdownAsync().WaitAsync(TestTimeout);
      manager.Dispose();
    }
  }

#pragma warning disable MEAI001
  [Theory]
  [InlineData(LlmApi.OpenAIResponses, "[\"low\",\"high\"]", "low", "low")]
  [InlineData(LlmApi.OpenAIResponses, "[\"low\",\"high\"]", "extraHigh", "high")]
  [InlineData(LlmApi.OpenAIResponses, "[\"medium\",\"low\"]", "high", "low")]
  [InlineData(LlmApi.OpenAIResponses, "[\"low\",\"none\"]", "high", "none")]
  [InlineData(LlmApi.OpenAIResponses, "[\"xhigh\"]", "high", "xhigh")]
  [InlineData(LlmApi.OpenAIChatCompletions, "[\"low\",\"high\"]", "extraHigh", "high")]
  [InlineData(LlmApi.OpenAIChatCompletions, "[\"xhigh\"]", "high", "xhigh")]
  [InlineData(LlmApi.OpenAIChatCompletions, "[\"none\"]", "high", "none")]
  [InlineData(LlmApi.OpenAIChatCompletions, "[\"medium\"]", "high", "medium")]
  [InlineData(LlmApi.OpenAIChatCompletions, "[\"low\"]", "high", "low")]
  [InlineData(LlmApi.OpenAIResponses, "[]", "high", null)]
  [InlineData(LlmApi.OpenAIResponses, "[\"high\"]", null, null)]
  [InlineData(LlmApi.AnthropicMessages, "[\"high\"]", "high", null, false)]
  [InlineData(LlmApi.AnthropicMessages, "[\"high\"]", "high", null)]
  [InlineData(LlmApi.AnthropicMessages, "[\"low\",\"high\"]", "low", "low", true)]
  [InlineData(LlmApi.AnthropicMessages, "[\"xhigh\",\"max\"]", "max", "max", true)]
  [InlineData(LlmApi.AnthropicMessages, "[\"xhigh\",\"max\"]", "extraHigh", "xhigh", true)]
  [InlineData(LlmApi.AnthropicMessages, "[\"none\",\"minimal\",\"unknown\"]", "high", null, true)]
  [InlineData(LlmApi.AnthropicMessages, "null", "high", null, true)]
  public async Task CopilotReasoningMatchesModelAndTransport(LlmApi api, string advertised,
      string? selected, string? expected, bool? adaptiveThinking = null) {
    string endpoint = api switch {
      LlmApi.OpenAIResponses => "/responses",
      LlmApi.OpenAIChatCompletions => "/chat/completions",
      LlmApi.AnthropicMessages => "/v1/messages",
      _ => throw new InvalidOperationException()
    };
    string catalog = $$"""
        {"data":[{"id":"fixture","model_picker_enabled":true,"supported_endpoints":["{{endpoint}}"],
          "capabilities":{"supports":{"reasoning_effort":{{advertised}},"adaptive_thinking":{{JsonSerializer.Serialize(adaptiveThinking)}} } } }] }
        """;
    using var database = new TemporaryDatabase();
    using UrdStore store = TestProfileSecrets.Open(database.Path);
    using var handler = new ControlledProviderHandler((request, _) => Task.FromResult(request.Method == HttpMethod.Get
        ? Reply(catalog, "application/json", request)
        : Reply(api switch {
          LlmApi.OpenAIResponses => ProviderModelStreams.Responses(model: "fixture"),
          LlmApi.OpenAIChatCompletions => ProviderModelStreams.ChatText("hello", "fixture"),
          _ => AnthropicStream.Replace("fixture-messages", "fixture", StringComparison.Ordinal)
        }, "text/event-stream", request)));
    using var manager = new ProviderManager(store, () => new Uri("http://localhost/auth/callback"), handler,
        copilotClientId: ClientId);
    try {
      ProviderConnection connection = await manager.AddGitHubCopilotAsync("GitHub Copilot");
      store.Providers.SetCredentials(connection.Id, 0, new(ClientId, "42", "octocat"),
          new(null, AccessToken, "synthetic-github-access", null, DateTimeOffset.UtcNow.AddHours(1), []));
      ProviderModelCatalog discovered = await manager.RefreshModelCatalogAsync(connection.Id).WaitAsync(TestTimeout);
      Assert.Equal(adaptiveThinking, Assert.Single(discovered.Models).SupportsAdaptiveThinking);
      using IChatClient client = manager.CreateChatClient(connection, api);
      ChatOptions options = selected is null ? new() { ModelId = "fixture" }
          : new LlmSelection(connection, "fixture", selected, ModelFamily.Other, true, ModelApi: api).CreateChatOptions();
      await client.GetResponseAsync([new(ChatRole.User, "Say hello")], options).WaitAsync(TestTimeout);

      Assert.Equal(selected, ModelReasoning.ReadExplicit(options));
      ScriptedOpenAIRequest sent = Assert.Single(handler.Requests, request => request.Method == HttpMethod.Post);
      Assert.Equal(endpoint, sent.Uri.AbsolutePath);
      using JsonDocument body = JsonDocument.Parse(sent.Body);
      JsonElement root = body.RootElement;
      string? actual = api switch {
        LlmApi.OpenAIResponses when root.TryGetProperty("reasoning", out JsonElement reasoning)
            && reasoning.TryGetProperty("effort", out JsonElement responseEffort) => responseEffort.GetString(),
        LlmApi.OpenAIChatCompletions when root.TryGetProperty("reasoning_effort", out JsonElement chatEffort) => chatEffort.GetString(),
        LlmApi.AnthropicMessages when root.TryGetProperty("output_config", out JsonElement output) => output.GetProperty("effort").GetString(),
        _ => null
      };
      Assert.Equal(expected, actual);
      if (api == LlmApi.AnthropicMessages) {
        if (expected is null) {
          Assert.False(root.TryGetProperty("thinking", out _));
          Assert.False(root.TryGetProperty("output_config", out _));
        } else {
          Assert.Equal("adaptive", root.GetProperty("thinking").GetProperty("type").GetString());
        }
        Assert.False(root.TryGetProperty("reasoning_effort", out _));
        Assert.False(root.TryGetProperty("reasoning", out _));
      }
    } finally {
      await manager.ShutdownAsync().WaitAsync(TestTimeout);
    }
  }
#pragma warning restore MEAI001

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task ExplicitRefreshIsRejectedWhileSignInRefreshIsActive(bool fail) {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestProfileSecrets.Open(database.Path);
    TaskCompletionSource refreshing = Signal(), release = Signal();
    int catalogRequests = 0;
    long expiresAt = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
    var handler = new ControlledProviderHandler(async (request, token) => {
      switch (request.RequestUri!.AbsolutePath) {
        case "/login/device/code":
          return Reply("""{"device_code":"fixture-device","user_code":"TEST-CODE","verification_uri":"https://github.com/login/device","interval":1,"expires_in":60}""", "application/json");
        case "/login/oauth/access_token":
          return Reply("""{"access_token":"synthetic-github-access","token_type":"bearer"}""", "application/json");
        case "/user":
          return Reply("""{"id":42,"login":"octocat"}""", "application/json");
        case "/copilot_internal/v2/token":
          return Reply($$"""{"token":"{{AccessToken}}","expires_at":{{expiresAt}}}""", "application/json");
        case "/models":
          Interlocked.Increment(ref catalogRequests);
          refreshing.TrySetResult();
          await release.Task.WaitAsync(token);
          return fail ? new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{}") }
              : Reply(Catalog, "application/json");
        default:
          throw new InvalidOperationException($"Unexpected fixture request: {request.RequestUri}");
      }
    });
    using var manager = new ProviderManager(store, () => new Uri("http://localhost/auth/callback"), handler,
        copilotClientId: ClientId);
    try {
      ProviderConnection connection = await manager.AddGitHubCopilotAsync("GitHub Copilot");
      ProviderSignIn signIn = await manager.BeginSignInAsync(connection.Id).WaitAsync(TestTimeout);
      await refreshing.Task.WaitAsync(TestTimeout);
      Assert.Equal(ProviderSignInStatus.Completing, (await manager.GetSignInAsync(signIn.Id)).Status);

      var duplicate = await Assert.ThrowsAsync<ProviderOperationException>(
          () => manager.RefreshModelCatalogAsync(connection.Id).WaitAsync(TestTimeout));
      Assert.Equal(ProviderFailure.CatalogRefreshInProgress, duplicate.Failure);
      Assert.Equal(1, Volatile.Read(ref catalogRequests));
      release.TrySetResult();

      using var timeout = new CancellationTokenSource(TestTimeout);
      ProviderSignIn completed;
      do {
        completed = await manager.GetSignInAsync(signIn.Id, timeout.Token);
        if (completed.Status == ProviderSignInStatus.Completing)
          await Task.Delay(10, timeout.Token);
      } while (completed.Status == ProviderSignInStatus.Completing);
      Assert.Equal(ProviderSignInStatus.Completed, completed.Status);
      Assert.Equal(fail, completed.CatalogRefreshFailed);
      Assert.Null(completed.Error);
      Assert.Equal(1, Volatile.Read(ref catalogRequests));
      Assert.Equal(fail ? 0 : 3, (await manager.GetModelCatalogAsync(connection.Id)).Models.Count);
      Assert.Equal(AccessToken, store.Providers.Get(connection.Id).Credentials!.AccessToken);
    } finally {
      release.TrySetResult();
      await manager.ShutdownAsync().WaitAsync(TestTimeout);
    }
  }

  [Theory]
  [InlineData(100, true)]
  [InlineData(99, false)]
  public async Task AnthropicReportsCacheReadsEvenWhenWritesCannotBePriced(int writes5m, bool priceable) {
    const string model = "fixture-anthropic";
    string catalog = Catalog.Replace("fixture-messages", model, StringComparison.Ordinal);
    string stream = AnthropicStream.Replace("fixture-messages", model, StringComparison.Ordinal).Replace(
        "\"input_tokens\":3,\"output_tokens\":1,\"cache_read_input_tokens\":0,\"cache_creation_input_tokens\":0",
        "\"input_tokens\":14,\"output_tokens\":1,\"cache_read_input_tokens\":750,\"cache_creation_input_tokens\":100," +
        $"\"cache_creation\":{{\"ephemeral_5m_input_tokens\":{writes5m},\"ephemeral_1h_input_tokens\":0}}", StringComparison.Ordinal);
    using var database = new TemporaryDatabase();
    using UrdStore store = TestProfileSecrets.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    using var handler = new ControlledProviderHandler((request, _) => Task.FromResult(request.RequestUri!.AbsolutePath switch {
      "/models" => Reply(catalog, "application/json", request),
      "/v1/messages" => Reply(stream, "text/event-stream", request),
      _ => throw new InvalidOperationException($"Unexpected fixture request: {request.RequestUri}")
    }));
    await using var prices = await ModelsDevFeed.CreatePriceCatalogAsync(database.Path);
    using var manager = new ProviderManager(store, () => new Uri("http://localhost/auth/callback"), handler,
        prices: prices, copilotClientId: ClientId);
    try {
      ProviderConnection connection = await manager.AddGitHubCopilotAsync("GitHub Copilot");
      store.Providers.SetCredentials(connection.Id, 0, new(ClientId, "42", "octocat"),
          new(null, AccessToken, "synthetic-github-access", null, DateTimeOffset.UtcNow.AddHours(1), []));
      await manager.RefreshModelCatalogAsync(connection.Id).WaitAsync(TestTimeout);
      using IChatClient client = manager.CreateChatClient(connection, LlmApi.AnthropicMessages);
      var options = new ChatOptions {
        ModelId = model,
        AdditionalProperties = new() { [UsageContext.PropertyName] = new UsageContext(session, null, "conversation") }
      };
      await client.GetResponseAsync([new(ChatRole.User, "Say hello")], options).WaitAsync(TestTimeout);

      UsageRequest request = Assert.Single(store.ReadUsage(session).Recent);
      Assert.Equal(priceable ? 0.0000876m : null, request.CostUsd);
      Assert.Equal(!priceable, request.IsEstimate);
      Assert.Equal(new PromptCacheTotals(864, 750, 1, 1), store.Usage.ReadPromptCache(session).Session);
    } finally {
      await manager.ShutdownAsync().WaitAsync(TestTimeout);
    }
  }

  [Fact]
  public async Task ExpiredServiceTokenIsExchangedBeforeCatalogAccess() {
    const string githubToken = "synthetic-github-access";
    const string refreshedToken = "tid=fixture;proxy-ep=proxy.business.githubcopilot.com;example";
    long expiresAt = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
    using var database = new TemporaryDatabase();
    using UrdStore store = TestProfileSecrets.Open(database.Path);
    Guid connectionId = Guid.Empty;
    var handler = new ControlledProviderHandler((request, _) => {
      if (request.RequestUri == new Uri("https://api.github.com/copilot_internal/v2/token")) {
        Assert.Equal($"Bearer {githubToken}", request.Headers.Authorization?.ToString());
        AssertCopilotIdentity(request);
        return Task.FromResult(Reply($$"""{"token":"{{refreshedToken}}","expires_at":{{expiresAt}}}""", "application/json"));
      }
      Assert.Equal(new Uri("https://api.business.githubcopilot.com/models"), request.RequestUri);
      Assert.Null(store.Providers.Get(connectionId).Catalog);
      Assert.Equal($"Bearer {refreshedToken}", request.Headers.Authorization?.ToString());
      AssertCopilotHeaders(request);
      return Task.FromResult(Reply(Catalog, "application/json"));
    });
    var manager = new ProviderManager(store, () => new Uri("http://localhost/auth/callback"), handler,
        copilotClientId: ClientId);
    try {
      ProviderConnection connection = await manager.AddGitHubCopilotAsync("GitHub Copilot");
      connectionId = connection.Id;
      ProviderState state = store.Providers.SetCredentials(connection.Id, 0, new(ClientId, "42", "octocat"),
          new(null, "expired-service-token", githubToken, null, DateTimeOffset.UtcNow.AddMinutes(-1), []));
      Assert.True(store.Providers.SaveCatalog(connection.Id, state.Generation,
          new(connection.Id, DateTimeOffset.UtcNow, [new("stale", "Stale", Api: LlmApi.OpenAIResponses)])));

      ProviderModelCatalog catalog = await manager.RefreshModelCatalogAsync(connection.Id).WaitAsync(TestTimeout);

      Assert.Equal(3, catalog.Models.Count);
      Assert.Equal(2, handler.Requests.Count);
      ProviderCredentials saved = store.Providers.Get(connection.Id).Credentials!;
      Assert.Equal(refreshedToken, saved.AccessToken);
      Assert.Equal(githubToken, saved.RefreshToken);
      Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(expiresAt), saved.ExpiresAt);
    } finally {
      await manager.ShutdownAsync().WaitAsync(TestTimeout);
      manager.Dispose();
    }
  }

  [Fact]
  public async Task RefreshedEndpointDiscardsPreviousHealth() {
    const string githubToken = "synthetic-github-access";
    const string refreshedToken = "tid=fixture;proxy-ep=proxy.business.githubcopilot.com;example";
    long expiresAt = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
    using var database = new TemporaryDatabase();
    using UrdStore store = TestProfileSecrets.Open(database.Path);
    var handler = new ControlledProviderHandler((request, _) => {
      if (request.RequestUri!.Host == "api.github.com")
        return Task.FromResult(Reply($$"""{"token":"{{refreshedToken}}","expires_at":{{expiresAt}}}""", "application/json"));
      if (request.Method == HttpMethod.Get)
        return Task.FromResult(Reply(Catalog, "application/json"));
      return Task.FromResult(Reply(ProviderModelStreams.Responses(model: "fixture-responses"), "text/event-stream", request));
    });
    var manager = new ProviderManager(store, () => new Uri("http://localhost/auth/callback"), handler,
        copilotClientId: ClientId);
    try {
      ProviderConnection connection = await manager.AddGitHubCopilotAsync("GitHub Copilot");
      store.Providers.SetCredentials(connection.Id, 0, new(ClientId, "42", "octocat"),
          new(null, AccessToken, githubToken, null, DateTimeOffset.UtcNow.AddHours(1), []));
      await manager.RefreshModelCatalogAsync(connection.Id);
      using IChatClient client = manager.CreateChatClient(connection, LlmApi.OpenAIResponses);
      await ReadAsync(client, "fixture-responses");
      Assert.NotNull(manager.ReadHealth(connection.Id).LastUsefulProgressAt);
      ProviderState state = store.Providers.Get(connection.Id);
      Assert.True(store.Providers.SaveRefresh(connection.Id, state.Generation, state.CredentialVersion,
          state.Credentials! with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) }));
      await manager.RefreshModelCatalogAsync(connection.Id);
      Assert.Null(manager.ReadHealth(connection.Id).LastUsefulProgressAt);
    } finally {
      await manager.ShutdownAsync().WaitAsync(TestTimeout);
      manager.Dispose();
    }
  }

  [Fact]
  public async Task EndpointRefreshReleasesQueuedInferenceToNewHealth() {
    const string githubToken = "synthetic-github-access";
    const string refreshedToken = "tid=fixture;proxy-ep=proxy.business.githubcopilot.com;example";
    long expiresAt = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
    int inferenceCalls = 0;
    using var database = new TemporaryDatabase();
    using UrdStore store = TestProfileSecrets.Open(database.Path);
    var handler = new ControlledProviderHandler((request, _) => {
      if (request.RequestUri!.Host == "api.github.com")
        return Task.FromResult(Reply($$"""{"token":"{{refreshedToken}}","expires_at":{{expiresAt}}}""", "application/json"));
      if (request.Method == HttpMethod.Get)
        return Task.FromResult(Reply(Catalog, "application/json"));
      if (Interlocked.Increment(ref inferenceCalls) == 1) {
        var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { RequestMessage = request };
        limited.Headers.TryAddWithoutValidation("Retry-After", "60");
        return Task.FromResult(limited);
      }
      Assert.Equal("api.business.githubcopilot.com", request.RequestUri.Host);
      return Task.FromResult(Reply(ProviderModelStreams.Responses(model: "fixture-responses"), "text/event-stream", request));
    });
    var manager = new ProviderManager(store, () => new Uri("http://localhost/auth/callback"), handler,
        copilotClientId: ClientId);
    try {
      ProviderConnection connection = await manager.AddGitHubCopilotAsync("GitHub Copilot");
      store.Providers.SetCredentials(connection.Id, 0, new(ClientId, "42", "octocat"),
          new(null, AccessToken, githubToken, null, DateTimeOffset.UtcNow.AddHours(1), []));
      await manager.RefreshModelCatalogAsync(connection.Id);
      using IChatClient client = manager.CreateChatClient(connection, LlmApi.OpenAIResponses);
      Task<List<ChatResponseUpdate>> inference = ReadAsync(client, "fixture-responses");
      await WaitForQueueAsync(manager, connection.Id).WaitAsync(TestTimeout);
      ProviderState state = store.Providers.Get(connection.Id);
      Assert.True(store.Providers.SaveRefresh(connection.Id, state.Generation, state.CredentialVersion,
          state.Credentials! with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) }));
      await manager.RefreshModelCatalogAsync(connection.Id).WaitAsync(TestTimeout);
      try {
        await inference.WaitAsync(TestTimeout);
        Assert.Equal(2, inferenceCalls);
        Assert.NotNull(manager.ReadHealth(connection.Id).LastUsefulProgressAt);
      } catch (ProviderOperationException failure) when (failure.Failure == ProviderFailure.ConnectionChanged) {
        // The new endpoint invalidates the catalog before its refresh can complete.
        Assert.Equal(1, inferenceCalls);
      }
      Assert.Equal(0, manager.ReadHealth(connection.Id).WaitingCount);
    } finally {
      await manager.ShutdownAsync().WaitAsync(TestTimeout);
      manager.Dispose();
    }
  }

  private static async Task WaitForQueueAsync(ProviderManager manager, Guid connectionId) {
    using var timeout = new CancellationTokenSource(TestTimeout);
    while (manager.ReadHealth(connectionId).WaitingCount != 1)
      await Task.Delay(10, timeout.Token);
  }

  [Fact]
  public async Task DirectGrantCredentialsFromTheOldRouteRequireSignInWithoutRequests() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestProfileSecrets.Open(database.Path);
    var handler = new ControlledProviderHandler((_, _) => throw new InvalidOperationException("Unexpected outbound request"));
    var manager = new ProviderManager(store, () => new Uri("http://localhost/auth/callback"), handler,
        copilotClientId: ClientId);
    try {
      ProviderConnection connection = await manager.AddGitHubCopilotAsync("GitHub Copilot");
      store.Providers.SetCredentials(connection.Id, 0, new(ClientId, "42", "octocat"),
          new(null, "legacy-github-grant", null, null, null, [],
              CopilotEndpoint: new Uri("https://api.business.githubcopilot.com/")));
      ProviderState saved = store.Providers.Get(connection.Id);
      Assert.Equal(ProviderRoute.GitHubCopilot, saved.Connection.Route);
      Assert.NotNull(saved.Credentials);
      Assert.False(GitHubCopilotAuthentication.HasGrant(saved.Credentials));
      Assert.True((await manager.GetCredentialStatusAsync(connection.Id)).RequiresSignIn);

      ProviderOperationException failure = await Assert.ThrowsAsync<ProviderOperationException>(() =>
          manager.RefreshModelCatalogAsync(connection.Id).WaitAsync(TestTimeout));
      Assert.Equal(ProviderFailure.AuthenticationRequired, failure.Failure);
      Assert.True((await manager.GetCredentialStatusAsync(connection.Id)).RequiresSignIn);
      Assert.Empty(handler.Requests);
    } finally {
      await manager.ShutdownAsync().WaitAsync(TestTimeout);
      manager.Dispose();
    }
  }

  private static void AssertCopilotHeaders(HttpRequestMessage request) {
    AssertCopilotIdentity(request);
    Assert.Equal(GitHubCopilotModels.ApiVersion, Assert.Single(request.Headers.GetValues("X-GitHub-Api-Version")));
  }

  private static void AssertCopilotIdentity(HttpRequestMessage request) {
    Assert.Equal(GitHubCopilotRequest.UserAgent, request.Headers.UserAgent.ToString());
    Assert.Equal("vscode/1.107.0", Assert.Single(request.Headers.GetValues("Editor-Version")));
    Assert.Equal("copilot-chat/0.35.0", Assert.Single(request.Headers.GetValues("Editor-Plugin-Version")));
    Assert.Equal("vscode-chat", Assert.Single(request.Headers.GetValues("Copilot-Integration-Id")));
  }

  private static HttpResponseMessage Reply(string body, string mediaType, HttpRequestMessage? request = null) => new(HttpStatusCode.OK) {
    RequestMessage = request,
    Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(body))) { Headers = { ContentType = new(mediaType) } }
  };

  private static async Task<List<ChatResponseUpdate>> ReadAsync(IChatClient client, string model) {
    var updates = new List<ChatResponseUpdate>();
    await foreach (ChatResponseUpdate update in client.GetStreamingResponseAsync(
        [new(ChatRole.User, "Say hello")], new() { ModelId = model }))
      updates.Add(update);
    return updates;
  }

  private sealed class ImmediateRetryClock : TimeProvider {
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        base.CreateTimer(callback, state, TimeSpan.Zero, period);
  }

  private const string AnthropicStream = """
      event: message_start
      data: {"type":"message_start","message":{"id":"msg_fixture","type":"message","role":"assistant","model":"fixture-messages","content":[],"stop_reason":null,"stop_sequence":null,"usage":{"input_tokens":3,"output_tokens":1,"cache_read_input_tokens":0,"cache_creation_input_tokens":0}}}

      event: content_block_start
      data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

      event: content_block_delta
      data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"hello"}}

      event: content_block_stop
      data: {"type":"content_block_stop","index":0}

      event: message_delta
      data: {"type":"message_delta","delta":{"stop_reason":"end_turn","stop_sequence":null},"usage":{"output_tokens":2}}

      event: message_stop
      data: {"type":"message_stop"}
      """ + "\n\n";
}
