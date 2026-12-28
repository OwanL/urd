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

public sealed class ProviderManagerTests {
  [Fact]
  public async Task LlamaCppUsesInputModalitiesAndRuntimeContextNotTrainingLength() {
    // llama-server /v1/models: meta may be null during load; newer servers advertise architecture.
    using var handler = new ScriptedOpenAIHandler("""
        {"object":"list","data":[
          {"id":"../models/Meta-Llama-3.1-8B-Instruct-Q4_K_M.gguf","object":"model","owned_by":"llamacpp",
           "architecture":{"input_modalities":["text"],"output_modalities":["text"]},"meta":{"n_ctx_train":131072}},
          {"id":"loaded","owned_by":"llamacpp","meta":{"n_ctx":65536,"n_ctx_train":128000},
           "architecture":{"input_modalities":["text","image"],"output_modalities":["text"]}},
          {"id":"loading","owned_by":"llamacpp","meta":null},
          {"id":"tts","owned_by":"llamacpp","architecture":{"output_modalities":["audio"]}}
        ]}
        """, "application/json");
    using var http = new HttpClient(handler);
    var connection = new ProviderConnection(Guid.NewGuid(), "Fixture", ProviderRoute.Custom,
        LlmApi.OpenAIChatCompletions, new("http://localhost:8080/v1/"), AuthenticationMethod.None);
    var models = await new OpenAIModelProbe(http).GetModelsAsync(connection, null, default);
    Assert.Collection(models, model => {
      Assert.False(model.SupportsImages);
      Assert.Null(model.ContextWindow);
    }, model => {
      Assert.True(model.SupportsImages);
      Assert.Equal(65_536, model.ContextWindow);
    }, model => {
      Assert.Null(model.SupportsImages);
      Assert.Null(model.ContextWindow);
    });
    Assert.Equal("/v1/models", Assert.Single(handler.Requests).Uri.AbsolutePath);
  }

  [Fact]
  public async Task OpenRouterUsesKeyScopedListingAndKeepsInputRestrictionsThroughSelection() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestProfileSecrets.Open(database.Path);
    using var handler = new ScriptedOpenAIHandler("""
        {"data":[
          {"id":"scaledown/toolcall-fast:free","name":"ScaleDown: Toolcall Fast (free)","context_length":100000,
           "architecture":{"input_modalities":["text"],"output_modalities":["text"]},
           "top_provider":{"context_length":100000,"max_completion_tokens":90000}},
          {"id":"~google/gemini-helium-latest","name":"Google: Gemini Helium Latest","context_length":1048576,
           "architecture":{"input_modalities":["audio","file","image","text","video"],"output_modalities":["text"]},
           "endpoints":["/api/v1/chat/completions","/api/v1/completions","/api/v1/messages","/api/v1/responses"],
           "top_provider":{"context_length":1048576,"max_completion_tokens":65536}},
          {"id":"google/gemini-helium:batch","endpoints":["/api/v1/batches"]},
          {"id":"embedding-only","architecture":{"input_modalities":["text"],"output_modalities":["embeddings"]}}
        ]}
        """, "application/json");
    var manager = Manager(store, handler);
    try {
      ProviderConnection connection = await manager.AddCustomAsync(new("Router", LlmApi.OpenAIChatCompletions,
          new("https://openrouter.ai/api/v1"), AuthenticationMethod.ApiKey));
      await manager.SetApiKeyAsync(connection, "synthetic-managed-key");
      ProviderModelCatalog catalog = await manager.RefreshModelCatalogAsync(connection.Id).WaitAsync(TestTimeout);
      ScriptedOpenAIRequest request = Assert.Single(handler.Requests);
      Assert.Equal(new Uri("https://openrouter.ai/api/v1/models/user"), request.Uri);
      Assert.Equal("Bearer synthetic-managed-key", request.Authorization);
      Assert.Collection(catalog.Models, model => {
        Assert.Equal("ScaleDown: Toolcall Fast (free)", model.Name);
        Assert.Equal(100_000, model.ContextWindow);
        Assert.Equal(90_000, model.MaxOutputTokens);
        Assert.False(model.SupportsImages);
        Assert.Null(model.ReasoningEfforts);
        Assert.Null(model.Price);
      }, model => Assert.True(model.SupportsImages));
      const string id = "scaledown/toolcall-fast:free";
      async Task<LlmSelection> SelectAsync() => Assert.Single(await manager.ListAssignedSelectionsAsync(
          [new(connection.Id, id)], null, CancellationToken.None));
      Assert.False((await SelectAsync()).SupportsImages);
      await manager.SaveModelSettingsAsync(new(connection.Id, id, ModelFamily.Other, SupportsImages: true));
      Assert.False((await SelectAsync()).SupportsImages);
    } finally {
      await CloseAsync(manager);
    }
  }

  [Fact]
  public async Task OpenCodeGoRefreshMirrorsAllChatModelsRegardlessOfNativeApiOrPlanMetadata() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestProfileSecrets.Open(database.Path);
    string listing = """
        {"data":[
          {"id":"native","type":"chat","name":"New Model","canonical_id":"maker/new","family":"new",
           "release_date":"2026-08-04","limit":{"context":1000000,"output":64000},
           "modalities":{"input":["text","image/png"]},"capabilities":{"reasoning":{"effort":["max","low","max","future"]}},
           "api":{"messages":{"base_url":"https://other.invalid/"}}},
          {"id":"free","type":"chat","go":{"monthly_usage":null},"api":{"responses":{}}},
          {"id":"future","type":"chat","name":"New Model","capabilities":{"tools":{"supported":false}}},
          {"id":"classify","type":"decision"},{"id":"vector","type":"embedding"}
        ]}
        """;
    using var handler = new ControlledProviderHandler((request, _) => {
      Assert.Equal(new Uri("https://opencode.ai/inference/go/v1/models"), request.RequestUri);
      Assert.Equal("Bearer synthetic-managed-key", request.Headers.Authorization?.ToString());
      Assert.StartsWith("Urd/", request.Headers.UserAgent.ToString(), StringComparison.Ordinal);
      Assert.False(request.Headers.Contains("x-opencode-session"));
      return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
        Content = new StringContent(listing, Encoding.UTF8, "application/json")
      });
    });
    var manager = Manager(store, handler);
    try {
      ProviderConnection connection = await manager.AddCustomAsync(new("Renamed", LlmApi.OpenAIChatCompletions,
          new("https://opencode.ai/inference/go/openai/v1"), AuthenticationMethod.ApiKey));
      await manager.SetApiKeyAsync(connection, "synthetic-managed-key");
      await manager.RefreshModelCatalogAsync(connection.Id).WaitAsync(TestTimeout);
      var cached = (await manager.GetModelCatalogAsync(connection.Id)).Models;
      Assert.Equal(["native", "free", "future"], cached.Select(model => model.Id));
      Assert.Equal(["New Model", "free", "New Model"], cached.Select(model => model.Name));
      Assert.All(cached, model => Assert.True(model.CanSelect(connection)));
      Assert.Equal(1_000_000, cached[0].ContextWindow);
      Assert.Equal(64_000, cached[0].MaxOutputTokens);
      Assert.Equal(["max", "low"], cached[0].ReasoningEfforts);
      Assert.True(cached[0].SupportsImages);
      Assert.Equal("maker/new", cached[0].CanonicalModelId);
      Assert.Equal("new", cached[0].ModelSeries);
      Assert.Equal("2026-08-04", cached[0].ReleaseDate);
      Assert.Empty(cached[1].ReasoningEfforts!);

      listing = """{"data":[{"id":"replacement","name":"Latest","type":"chat"}]}""";
      await manager.RefreshModelCatalogAsync(connection.Id).WaitAsync(TestTimeout);
      listing = """{"data":[{"id":"untyped"}]}""";
      var failure = await Assert.ThrowsAsync<ProviderOperationException>(() => manager.RefreshModelCatalogAsync(connection.Id));
      Assert.Equal(ProviderFailure.InvalidProviderResponse, failure.Failure);
      Assert.Equal("replacement", Assert.Single((await manager.GetModelCatalogAsync(connection.Id)).Models).Id);
    } finally {
      await CloseAsync(manager);
    }
  }

  [Theory]
  [InlineData("https://opencode.ai/inference/go/openai/v1/", AuthenticationMethod.None)]
  [InlineData("https://opencode.ai/inference/openai/v1/", AuthenticationMethod.ApiKey)]
  [InlineData("https://opencode.ai.invalid/inference/go/openai/v1/", AuthenticationMethod.ApiKey)]
  [InlineData("https://openrouter.ai/api/v1/", AuthenticationMethod.None)]
  [InlineData("https://openrouter.ai/prefix/v1/", AuthenticationMethod.ApiKey)]
  [InlineData("https://openrouter.ai.invalid/api/v1/", AuthenticationMethod.ApiKey)]
  public async Task OtherCatalogRequestsKeepTheirConfiguredModelsPath(string url, AuthenticationMethod authentication) {
    using var handler = new ScriptedOpenAIHandler("""
        {"data":[{"id":"fixture","context_length":100000,"architecture":{"input_modalities":["text","image"]}}]}
        """, "application/json");
    using var http = new HttpClient(handler);
    var connection = new ProviderConnection(Guid.NewGuid(), "Fixture", ProviderRoute.Custom,
        LlmApi.OpenAIChatCompletions, new(url), authentication);
    var model = Assert.Single(await new OpenAIModelProbe(http).GetModelsAsync(connection,
        new("synthetic-managed-key", null, null, null, null, []), default));
    var request = Assert.Single(handler.Requests);
    Assert.Equal(new Uri(url + "models"), request.Uri);
    Assert.Equal(authentication == AuthenticationMethod.None ? null : "Bearer synthetic-managed-key", request.Authorization);
    Assert.Null(model.ContextWindow);
    Assert.Null(model.SupportsImages);
  }

  [Theory]
  [InlineData(HttpStatusCode.Unauthorized, ProviderFailure.AuthenticationRequired)]
  [InlineData(HttpStatusCode.Forbidden, ProviderFailure.PlanAccessDenied)]
  [InlineData(HttpStatusCode.NotFound, ProviderFailure.DiscoveryUnsupported)]
  public async Task OpenRouterNeverRetriesAgainstPublicCatalog(HttpStatusCode status, ProviderFailure expected) {
    using var handler = new ScriptedOpenAIHandler("{}", "application/json", status);
    using var http = new HttpClient(handler);
    var connection = new ProviderConnection(Guid.NewGuid(), "Fixture", ProviderRoute.Custom,
        LlmApi.OpenAIChatCompletions, new("https://openrouter.ai/api/v1/"), AuthenticationMethod.ApiKey);
    var failure = await Assert.ThrowsAsync<ProviderOperationException>(() => new OpenAIModelProbe(http)
        .GetModelsAsync(connection, new("synthetic-managed-key", null, null, null, null, []), default));
    Assert.Equal(expected, failure.Failure);
    Assert.Equal("/api/v1/models/user", Assert.Single(handler.Requests).Uri.AbsolutePath);
  }

  [Theory]
  [InlineData("""{"data":[{"id":"duplicate"},{"id":"duplicate"}]}""")]
  [InlineData("""{"data":[{"id":"conflict","architecture":{"input_modalities":["text"],"input_modalities":["text","image"]}}]}""")]
  [InlineData("""{"data":[{"id":"bad\nid"}]}""")]
  [InlineData("""{"data":[{"id":"partial"}],"links":{"next":"https://other.invalid/models"}}""")]
  public async Task InvalidCatalogKeepsLastGoodSnapshot(string invalidCatalog) {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestProfileSecrets.Open(database.Path);
    using var handler = new ScriptedOpenAIHandler(invalidCatalog, "application/json");
    var manager = Manager(store, handler);
    try {
      ProviderConnection connection = await manager.AddCustomAsync(new("Router", LlmApi.OpenAIChatCompletions,
          new("https://openrouter.ai/api/v1"), AuthenticationMethod.ApiKey));
      await manager.SetApiKeyAsync(connection, "synthetic-managed-key");
      var state = store.Providers.Get(connection.Id);
      Assert.True(store.Providers.SaveCatalog(connection.Id, state.Generation, new(connection.Id, DateTimeOffset.UtcNow,
          [new("previous", "Previous")])));
      var failure = await Assert.ThrowsAsync<ProviderOperationException>(
          () => manager.RefreshModelCatalogAsync(connection.Id).WaitAsync(TestTimeout));
      Assert.Equal(ProviderFailure.InvalidProviderResponse, failure.Failure);
      Assert.Single(handler.Requests);
      Assert.Equal("previous", Assert.Single((await manager.GetModelCatalogAsync(connection.Id)).Models).Id);
    } finally {
      await CloseAsync(manager);
    }
  }

  [Theory]
  [InlineData(0)]
  [InlineData(1)]
  public async Task CatalogByteLimitIsInclusive(int extraBytes) {
    using var handler = new ScriptedOpenAIHandler(CatalogBody().PadRight(8 * 1024 * 1024 + extraBytes), "application/json") {
      FailAtEnd = extraBytes > 0
    };
    using var http = new HttpClient(handler);
    var connection = new ProviderConnection(Guid.NewGuid(), "Fixture", ProviderRoute.Custom,
        LlmApi.OpenAIChatCompletions, new("https://fixture.invalid/v1/"), AuthenticationMethod.None);
    var probe = new OpenAIModelProbe(http);
    if (extraBytes == 0) {
      Assert.Single(await probe.GetModelsAsync(connection, null, default));
    } else {
      var failure = await Assert.ThrowsAsync<ProviderOperationException>(() => probe.GetModelsAsync(connection, null, default));
      Assert.Equal(ProviderFailure.InvalidProviderResponse, failure.Failure);
      Assert.False(handler.ReachedEnd.Task.IsCompleted);
    }
    Assert.Equal(1, handler.StreamDisposals);
  }

  [Theory]
  [InlineData(AuthenticationMethod.None)]
  [InlineData(AuthenticationMethod.ApiKey)]
  public async Task CustomCatalogUsesOnlyItsConfiguredAuthentication(AuthenticationMethod authentication) {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestProfileSecrets.Open(database.Path);
    using var handler = new ScriptedOpenAIHandler(CatalogBody());
    var manager = Manager(store, handler);
    try {
      var settings = Settings(authentication);
      ProviderConnection connection = await manager.AddCustomAsync(settings);
      ProviderModelCatalog empty = await manager.GetModelCatalogAsync(connection.Id);
      Assert.Empty(empty.Models);

      if (authentication == AuthenticationMethod.ApiKey) {
        ProviderOperationException missing = await Assert.ThrowsAsync<ProviderOperationException>(
            () => manager.RefreshModelCatalogAsync(connection.Id));
        Assert.Equal(ProviderFailure.AuthenticationRequired, missing.Failure);
        Assert.Empty(handler.Requests);
        await manager.SetApiKeyAsync(connection, "synthetic-managed-key");
      }

      ProviderModelCatalog catalog = await manager.RefreshModelCatalogAsync(connection.Id).WaitAsync(TestTimeout);
      Assert.Equal(new ProviderModel("fixture-model", "fixture-model", Family: ModelFamily.Other),
          Assert.Single(catalog.Models));
      ScriptedOpenAIRequest request = Assert.Single(handler.Requests);
      Assert.Equal(new Uri("https://fixture.invalid/prefix/v1/models"), request.Uri);
      Assert.Equal(authentication == AuthenticationMethod.ApiKey ? "Bearer synthetic-managed-key" : null, request.Authorization);
    } finally {
      await CloseAsync(manager);
    }
  }

  [Fact]
  public async Task CatalogReadsEnrichReferencePricesWithoutSavingThem() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestProfileSecrets.Open(database.Path);
    using var handler = new ScriptedOpenAIHandler("""
        {"object":"list","data":[{"id":"gpt-5.4","object":"model","created":1700000000,"owned_by":"openai"},
        {"id":"unknown-fixture","object":"model","created":1700000000,"owned_by":"openai"}]}
        """);
    await using var prices = await ModelsDevFeed.CreatePriceCatalogAsync(database.Path);
    var manager = Manager(store, handler, prices);
    try {
      ProviderConnection connection = await manager.AddOpenAIAsync("OpenAI");
      await manager.SetApiKeyAsync(connection, "synthetic-key");
      ProviderModelCatalog refreshed = await manager.RefreshModelCatalogAsync(connection.Id).WaitAsync(TestTimeout);
      ProviderModelPrice price = Assert.IsType<ProviderModelPrice>(refreshed.Models.Single(model => model.Id == "gpt-5.4").Price);
      Assert.Equal((2m, 10m, 0.1m), (price.InputPerMillion, price.OutputPerMillion, price.CachedInputPerMillion));
      Assert.Contains("#openai/gpt-5.4", price.Source);
      Assert.NotEqual(default, price.CapturedAt);
      Assert.Null(refreshed.Models.Single(model => model.Id == "unknown-fixture").Price);
      Assert.All(refreshed.Models, model => Assert.Equal(ModelFamily.OpenAI, model.Family));

      ProviderModelCatalog cached = await manager.GetModelCatalogAsync(connection.Id);
      Assert.Equal(price, cached.Models.Single(model => model.Id == "gpt-5.4").Price);
      Assert.Null(cached.Models.Single(model => model.Id == "unknown-fixture").Price);
      Assert.All(store.Providers.Get(connection.Id).Catalog!.Models, model => {
        Assert.Null(model.Price);
        Assert.Null(model.Family);
      });

      var state = store.Providers.Get(connection.Id);
      var supplied = new ProviderModelPrice(1m, 2m, "fixture", DateTimeOffset.UtcNow);
      Assert.True(store.Providers.SaveCatalog(connection.Id, state.Generation, new(connection.Id, DateTimeOffset.UtcNow,
          [new("gpt-5.4", "GPT-5.4", Price: supplied)])));
      Assert.Equal(supplied, Assert.Single((await manager.GetModelCatalogAsync(connection.Id)).Models).Price);
    } finally {
      await CloseAsync(manager);
    }
  }

  [Theory]
  [InlineData("https://ollama.com", true, false)]
  [InlineData("https://ollama.com", true, true)]
  [InlineData("https://ollama.com.fixture.invalid", false, false)]
  public async Task OllamaUsesTrustedCloudTargetsForPricesButKeepsTheRequestedId(string remoteHost, bool trusted, bool reportsTarget) {
    const string alias = "fixture:cloud";
    const string remote = "fixture-chat:397b";
    string reported = reportsTarget ? remote : alias;
    using var database = new TemporaryDatabase();
    using UrdStore store = TestProfileSecrets.Open(database.Path);
    using var handler = new ControlledProviderHandler((request, _) => Task.FromResult(request.RequestUri!.AbsolutePath switch {
      "/prefix/v1/models" => CatalogResponse(alias),
      "/prefix/api/tags" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($$"""
        {"models":[{"name":"{{alias}}","remote_model":"{{remote}}","remote_host":"{{remoteHost}}"}]}
        """) },
      "/prefix/v1/chat/completions" => StreamResponse(request, ProviderModelStreams.ChatText("Hi", reported,
          new { prompt_tokens = 20, completion_tokens = 2, total_tokens = 22 })),
      _ => throw new Xunit.Sdk.XunitException($"Unexpected provider request: {request.RequestUri.AbsolutePath}")
    }));
    await using var prices = await ModelsDevFeed.CreatePriceCatalogAsync(database.Path);
    var manager = Manager(store, handler, prices);
    try {
      ProviderConnection connection = await manager.AddCustomAsync(new("Fixture", LlmApi.OpenAIChatCompletions,
        new Uri("https://fixture.invalid/prefix/v1"), AuthenticationMethod.ApiKey));
      await manager.SetApiKeyAsync(connection, "synthetic-managed-key");
      await manager.RefreshModelCatalogAsync(connection.Id).WaitAsync(TestTimeout);
      ProviderModel model = Assert.Single((await manager.GetModelCatalogAsync(connection.Id)).Models);
      Assert.Equal(alias, model.Id);
      (decimal?, decimal?) expectedRates = trusted ? (4m, 8m) : (null, null);
      Assert.Equal(expectedRates, (model.Price?.InputPerMillion, model.Price?.OutputPerMillion));
      Assert.Null(handler.Requests[1].Authorization);

      using var client = manager.CreateChatClient(connection);
      await client.GetResponseAsync([new(ChatRole.User, "Hello")], new ChatOptions { ModelId = alias }).WaitAsync(TestTimeout);
      await manager.TestModelAsync(connection.Id, alias).WaitAsync(TestTimeout);
      Assert.Equal(4, handler.Requests.Count);
      Assert.All(handler.Requests.Skip(2), request => {
        using var body = JsonDocument.Parse(request.Body);
        Assert.Equal(alias, body.RootElement.GetProperty("model").GetString());
      });
      var usage = store.ReadUsage(null, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow).Recent;
      Assert.Equal(2, usage.Count);
      Assert.All(usage, request => {
        Assert.Equal(reported, request.Model);
        Assert.Equal(model.Price?.InputPerMillion, request.Rates?.Input);
        Assert.Equal(model.Price?.OutputPerMillion, request.Rates?.Output);
      });
    } finally {
      await CloseAsync(manager);
    }
  }

  [Fact]
  public async Task CompletedStreamCannotPublishSuccessAfterItsGrantChanges() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestProfileSecrets.Open(database.Path);
    var handler = new ControlledProviderHandler((request, _) => Task.FromResult(
        StreamResponse(request, ProviderModelStreams.Responses())));
    var manager = Manager(store, handler);
    try {
      ProviderConnection connection = await manager.AddCustomAsync(Settings(AuthenticationMethod.ApiKey));
      await manager.SetApiKeyAsync(connection, "synthetic-key");
      using var client = manager.CreateChatClient(connection);
      bool replaced = false;
      var failure = await Assert.ThrowsAsync<ProviderOperationException>(async () => {
        await foreach (var update in client.GetStreamingResponseAsync([new(ChatRole.User, "Hi")],
            new() { ModelId = "fixture-model" })) {
          Assert.Null(update.FinishReason);
          if (replaced || string.IsNullOrEmpty(update.Text))
            continue;
          // Advance the generation without triggering manager cancellation, isolating the final grant check.
          ProviderState current = store.Providers.Get(connection.Id);
          store.Providers.SetCredentials(connection.Id, current.Generation, null, current.Credentials!);
          replaced = true;
        }
      });
      Assert.True(replaced);
      Assert.Equal(ProviderFailure.ConnectionChanged, failure.Failure);
      Assert.Single(handler.Requests);
    } finally {
      await CloseAsync(manager);
    }
  }

  [Fact]
  public async Task CopilotRetryRejectsProtocolDriftUntilTheModelIsReselected() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestProfileSecrets.Open(database.Path);
    var entered = Signal();
    var release = Signal();
    var handler = new ControlledProviderHandler(async (request, token) => {
      string path = request.RequestUri!.AbsolutePath;
      if (path == "/models") {
        string api = entered.Task.IsCompleted ? "/chat/completions" : "/responses";
        return new(HttpStatusCode.OK) { Content = new StringContent($$"""
            {"data":[{"id":"fixture","model_picker_enabled":true,"supported_endpoints":["{{api}}"]}]}
            """, Encoding.UTF8, "application/json") };
      }
      if (path == "/responses") {
        Assert.True(entered.TrySetResult());
        await release.Task.WaitAsync(token);
        return new(HttpStatusCode.ServiceUnavailable) { RequestMessage = request };
      }
      Assert.Equal("/chat/completions", path);
      return StreamResponse(request, ProviderModelStreams.ChatText("hello", "fixture"));
    });
    var manager = new ProviderManager(store, () => new Uri("http://localhost/callback"), handler,
        copilotClientId: "fixture-client", retryClock: new ImmediateRetryClock());
    Task<ChatResponse>? pending = null;
    try {
      ProviderConnection connection = await manager.AddGitHubCopilotAsync("Copilot");
      store.Providers.SetCredentials(connection.Id, 0, new("fixture-client", "42", "octocat"),
          new(null, "synthetic-access", "synthetic-github", null, DateTimeOffset.UtcNow.AddHours(1), []));
      ProviderModel original = Assert.Single((await manager.RefreshModelCatalogAsync(connection.Id)).Models);
      Assert.Equal(LlmApi.OpenAIResponses, original.Api);
      var selection = new LlmSelection(connection, original.Id, null, ModelFamily.Other, true);
      Assert.Throws<ArgumentException>(() => manager.GetModel(selection));
      var bound = manager.GetModel(selection with { ModelApi = original.Api });
      Assert.Throws<ArgumentException>(() => bound.StreamAsync([], new() { ModelId = "different" }, default));
      using var client = manager.CreateChatClient(connection, original.Api);
      pending = client.GetResponseAsync([new(ChatRole.User, "Hi")], new() { ModelId = original.Id });
      await entered.Task.WaitAsync(TestTimeout);

      ProviderModel refreshed = Assert.Single((await manager.RefreshModelCatalogAsync(connection.Id).WaitAsync(TestTimeout)).Models);
      Assert.Equal(original.Id, refreshed.Id);
      Assert.Equal(LlmApi.OpenAIChatCompletions, refreshed.Api);
      release.TrySetResult();
      var failure = await Assert.ThrowsAsync<ProviderOperationException>(() => pending.WaitAsync(TestTimeout));
      Assert.Equal(ProviderFailure.ConnectionChanged, failure.Failure);
      Assert.Equal(3, handler.Requests.Count);

      using var reselected = manager.CreateChatClient(connection, refreshed.Api);
      ChatResponse reply = await reselected.GetResponseAsync([new(ChatRole.User, "Hi")],
          new() { ModelId = refreshed.Id }).WaitAsync(TestTimeout);
      Assert.Equal("hello", reply.Text);
      Assert.Equal(4, handler.Requests.Count);
    } finally {
      release.TrySetResult();
      await CloseAsync(manager, pending);
    }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task InvalidationJoinsCatalogCleanupAndRejectsLateResults(bool remove) {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestProfileSecrets.Open(database.Path);
    var entered = Signal();
    var cancelled = Signal();
    var release = Signal();
    int calls = 0;
    var handler = new ControlledProviderHandler(async (_, token) => {
      if (Interlocked.Increment(ref calls) == 1)
        return CatalogResponse("previous-model");
      using var registration = token.Register(() => cancelled.TrySetResult());
      entered.TrySetResult();
      await release.Task; // Return a valid stale snapshot even though the operation was cancelled.
      return CatalogResponse("late-model");
    });
    var manager = Manager(store, handler);
    Task<ProviderModelCatalog>? pending = null;
    Task? change = null;
    try {
      ProviderConnection connection = await manager.AddCustomAsync(Settings(AuthenticationMethod.ApiKey));
      await manager.SetApiKeyAsync(connection, "synthetic-original-key");
      await manager.RefreshModelCatalogAsync(connection.Id).WaitAsync(TestTimeout);

      pending = manager.RefreshModelCatalogAsync(connection.Id);
      await entered.Task.WaitAsync(TestTimeout);
      change = remove ? manager.RemoveAsync(connection.Id) : manager.SetApiKeyAsync(connection, "synthetic-replacement-key");
      await cancelled.Task.WaitAsync(TestTimeout);
      Assert.False(change.IsCompleted);
      if (remove)
        await Assert.ThrowsAsync<KeyNotFoundException>(() => manager.GetAsync(connection.Id));
      else
        Assert.Empty((await manager.GetModelCatalogAsync(connection.Id)).Models);

      release.TrySetResult();
      await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TestTimeout));
      await change.WaitAsync(TestTimeout);
      Assert.Equal(2, handler.Requests.Count);
      if (remove) {
        await Assert.ThrowsAsync<KeyNotFoundException>(() => manager.GetModelCatalogAsync(connection.Id));
        return;
      }
      ProviderModelCatalog cleared = await manager.GetModelCatalogAsync(connection.Id);
      Assert.Null(cleared.RefreshedAt);
      Assert.Empty(cleared.Models);
      Assert.True((await manager.GetCredentialStatusAsync(connection.Id)).HasCredentials);
    } finally {
      release.TrySetResult();
      await CloseAsync(manager, pending, change);
    }
  }

  [Theory]
  [InlineData(false, false)]
  [InlineData(true, false)]
  [InlineData(false, true)]
  public async Task CatalogRefreshObserverReceivesActiveAttemptOutcome(bool providerDeniesAccess, bool callerLeaves) {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    using var caller = new CancellationTokenSource();
    var entered = Signal();
    var release = Signal();
    var handler = new ControlledProviderHandler(async (_, cancellationToken) => {
      entered.TrySetResult();
      await release.Task.WaitAsync(cancellationToken);
      return providerDeniesAccess ? new(HttpStatusCode.Forbidden) : CatalogResponse("fixture-model");
    });
    var manager = Manager(store, handler);
    int notifications = 0;
    manager.CatalogRefreshed += () => notifications++;
    Task<ProviderModelCatalog>? first = null;
    Task<ProviderModelCatalog>? observer = null;
    try {
      ProviderConnection connection = await manager.AddCustomAsync(Settings(AuthenticationMethod.None));
      first = manager.RefreshOrObserveModelCatalogAsync(connection.Id, caller.Token);
      await entered.Task.WaitAsync(TestTimeout);
      observer = manager.RefreshOrObserveModelCatalogAsync(connection.Id, CancellationToken.None);
      Assert.False(observer.IsCompleted);
      var joined = await manager.StartModelCatalogRefreshAsync(connection.Id).WaitAsync(TestTimeout);
      Assert.Equal(ProviderModelRefreshStatus.Running, joined.Status);
      Assert.Equal(0, notifications);
      if (callerLeaves) {
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(TestTimeout));
      }
      release.TrySetResult();
      if (providerDeniesAccess) {
        ProviderOperationException failure = await Assert.ThrowsAsync<ProviderOperationException>(() => first.WaitAsync(TestTimeout));
        Assert.Equal(ProviderFailure.PlanAccessDenied, failure.Failure);
        Assert.Same(failure, await Assert.ThrowsAsync<ProviderOperationException>(() => observer.WaitAsync(TestTimeout)));
      } else {
        ProviderModelCatalog result = await observer.WaitAsync(TestTimeout);
        Assert.Equal("fixture-model", Assert.Single(result.Models).Id);
        if (!callerLeaves)
          Assert.Same(await first.WaitAsync(TestTimeout), result);
      }
      var status = await manager.GetModelCatalogRefreshStatusAsync(joined.OperationId);
      Assert.Equal(providerDeniesAccess ? ProviderModelRefreshStatus.Failed : ProviderModelRefreshStatus.Completed, status.Status);
      Assert.Equal(providerDeniesAccess ? 0 : 1, notifications);
      Assert.Single(handler.Requests);
    } finally {
      release.TrySetResult();
      await CloseAsync(manager, first, observer);
    }
  }

  [Fact]
  public async Task RemovalDuringCatalogNotificationInvalidatesOnlyTheActiveRefresh() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    var manager = Manager(store, new ScriptedOpenAIHandler(CatalogBody(), "application/json"));
    Task? removal = null;
    try {
      ProviderConnection connection = await manager.AddCustomAsync(Settings(AuthenticationMethod.None));
      var started = await manager.StartModelCatalogRefreshAsync(connection.Id);
      await WaitUntilAsync(async () => (await manager.GetModelCatalogRefreshStatusAsync(started.OperationId)).Status
          != ProviderModelRefreshStatus.Running);
      Assert.Equal(ProviderModelRefreshStatus.Completed, (await manager.GetModelCatalogRefreshStatusAsync(started.OperationId)).Status);

      var invalidated = Signal();
      manager.CatalogRefreshed += () => {
        removal = manager.RemoveAsync(connection.Id);
        invalidated.TrySetResult();
      };
      var next = await manager.StartModelCatalogRefreshAsync(connection.Id);
      await invalidated.Task.WaitAsync(TestTimeout);
      await removal!.WaitAsync(TestTimeout);
      var result = await manager.GetModelCatalogRefreshStatusAsync(next.OperationId);
      Assert.Equal(ProviderModelRefreshStatus.Failed, result.Status);
      Assert.Equal(nameof(ProviderFailure.ConnectionChanged), result.Reason);
      Assert.Equal(ProviderModelRefreshStatus.Completed, (await manager.GetModelCatalogRefreshStatusAsync(started.OperationId)).Status);
    } finally {
      await CloseAsync(manager, removal);
    }
  }

  [Fact]
  public async Task CatalogRefreshResultsExpireWithoutStartingMoreWork() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    var clock = new ManualProviderClock();
    var handler = new ScriptedOpenAIHandler(CatalogBody(), "application/json");
    var manager = new ProviderManager(store, () => new Uri("http://localhost:54321/api/providers/callback"),
        handler, retryClock: clock);
    try {
      ProviderConnection connection = await manager.AddCustomAsync(Settings(AuthenticationMethod.None));
      async Task<Guid> RefreshAsync() {
        var started = await manager.StartModelCatalogRefreshAsync(connection.Id);
        await WaitUntilAsync(async () => (await manager.GetModelCatalogRefreshStatusAsync(started.OperationId)).Status
            != ProviderModelRefreshStatus.Running);
        return started.OperationId;
      }

      Guid first = await RefreshAsync();
      Guid second = await RefreshAsync();
      Guid latest = second;
      for (int i = 0; i < 64; i++)
        latest = await RefreshAsync();
      await Assert.ThrowsAsync<KeyNotFoundException>(() => manager.GetModelCatalogRefreshStatusAsync(first));
      await Assert.ThrowsAsync<KeyNotFoundException>(() => manager.GetModelCatalogRefreshStatusAsync(second));
      clock.MoveWallTime(TimeSpan.FromHours(1));
      clock.Advance(TimeSpan.FromMinutes(9));
      Assert.Equal(ProviderModelRefreshStatus.Completed, (await manager.GetModelCatalogRefreshStatusAsync(latest)).Status);
      clock.Advance(TimeSpan.FromMinutes(1));
      await Assert.ThrowsAsync<KeyNotFoundException>(() => manager.GetModelCatalogRefreshStatusAsync(latest));
      Assert.Equal(66, handler.Requests.Count);
    } finally {
      await CloseAsync(manager);
    }
  }

  [Fact]
  public async Task CatalogRefreshRejectsDuplicatesButAllowsOtherConnectionsInParallel() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    var entered = Signal();
    var bothEntered = Signal();
    var release = Signal();
    var handler = new ControlledProviderHandler(async (request, token) => {
      Uri uri = request.RequestUri!;
      if (uri.AbsolutePath == "/api/tags")
        return new(HttpStatusCode.OK) { Content = new StringContent($$"""
            {"models":[{"name":"fixture","remote_model":"{{uri.Host}}","remote_host":"https://ollama.com"}]}
            """) };
      Assert.Equal("/v1/models", uri.AbsolutePath);
      if (uri.Host == "first.invalid")
        entered.TrySetResult();
      else
        bothEntered.TrySetResult();
      await release.Task.WaitAsync(token);
      return CatalogResponse("fixture");
    });
    var manager = Manager(store, handler);
    Task<ProviderModelCatalog>? first = null, duplicate = null, second = null;
    try {
      ProviderConnection one = await manager.AddCustomAsync(new("First", LlmApi.OpenAIChatCompletions,
          new Uri("https://first.invalid:11434/v1"), AuthenticationMethod.None));
      ProviderConnection two = await manager.AddCustomAsync(new("Second", LlmApi.OpenAIChatCompletions,
          new Uri("https://second.invalid:11434/v1"), AuthenticationMethod.None));
      first = manager.RefreshModelCatalogAsync(one.Id);
      await entered.Task.WaitAsync(TestTimeout);
      duplicate = manager.RefreshModelCatalogAsync(one.Id);
      var failure = await Assert.ThrowsAsync<ProviderOperationException>(() => duplicate.WaitAsync(TestTimeout));
      Assert.Equal(ProviderFailure.CatalogRefreshInProgress, failure.Failure);
      Assert.Single(handler.Requests);

      second = manager.RefreshModelCatalogAsync(two.Id);
      await bothEntered.Task.WaitAsync(TestTimeout);
      Assert.Equal(2, handler.Requests.Count);
      release.TrySetResult();
      await Task.WhenAll(first, second).WaitAsync(TestTimeout);
      Assert.Equal("first.invalid", Assert.Single((await manager.GetModelCatalogAsync(one.Id)).Models).OllamaRemoteModel);
      Assert.Equal("second.invalid", Assert.Single((await manager.GetModelCatalogAsync(two.Id)).Models).OllamaRemoteModel);
    } finally {
      release.TrySetResult();
      await CloseAsync(manager, first, duplicate, second);
    }
  }

  [Fact]
  public async Task FailedCatalogRefreshAllowsAnotherAttempt() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    int calls = 0;
    var handler = new ControlledProviderHandler((_, _) => Task.FromResult(
        Interlocked.Increment(ref calls) == 1
            ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
            : CatalogResponse("fixture-model")));
    var manager = Manager(store, handler);
    try {
      ProviderConnection connection = await manager.AddCustomAsync(Settings(AuthenticationMethod.None));
      await Assert.ThrowsAsync<ProviderOperationException>(
          () => manager.RefreshModelCatalogAsync(connection.Id).WaitAsync(TestTimeout));
      ProviderModelCatalog catalog = await manager.RefreshModelCatalogAsync(connection.Id).WaitAsync(TestTimeout);
      Assert.Single(catalog.Models);
      Assert.Equal(2, handler.Requests.Count);
    } finally {
      await CloseAsync(manager);
    }
  }

  [Fact]
  public async Task CancelledCatalogRefreshAllowsAnotherAttempt() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestProfileSecrets.Open(database.Path);
    var entered = Signal();
    int calls = 0;
    var handler = new ControlledProviderHandler(async (_, token) => {
      if (Interlocked.Increment(ref calls) == 1) {
        entered.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
      }
      return CatalogResponse("fixture-model");
    });
    var manager = Manager(store, handler);
    Task<ProviderModelCatalog>? pending = null;
    try {
      ProviderConnection connection = await manager.AddCustomAsync(Settings(AuthenticationMethod.ApiKey));
      await manager.SetApiKeyAsync(connection, "synthetic-original-key");
      pending = manager.RefreshModelCatalogAsync(connection.Id);
      await entered.Task.WaitAsync(TestTimeout);
      await manager.SetApiKeyAsync(connection, "synthetic-replacement-key").WaitAsync(TestTimeout);
      await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TestTimeout));
      ProviderModelCatalog catalog = await manager.RefreshModelCatalogAsync(connection.Id).WaitAsync(TestTimeout);
      Assert.Single(catalog.Models);
      Assert.Equal(2, handler.Requests.Count);
    } finally {
      await CloseAsync(manager, pending);
    }
  }

  private static ProviderManager Manager(UrdStore store, HttpMessageHandler handler, ModelPriceCatalog? prices = null) =>
      new(store, () => new Uri("http://localhost:54321/api/providers/callback"), handler, prices: prices);

  private static CustomProviderSettings Settings(AuthenticationMethod authentication) =>
      new("Fixture", LlmApi.OpenAIResponses, new Uri("https://fixture.invalid/prefix/v1"), authentication);

  private static string CatalogBody(string id = "fixture-model") => $$"""
      {"object":"list","data":[{"id":"{{id}}","object":"model","created":1700000000,"owned_by":"fixture"}]}
      """;

  private static HttpResponseMessage StreamResponse(HttpRequestMessage request, string body) => new(HttpStatusCode.OK) {
    RequestMessage = request,
    Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(body))) { Headers = { ContentType = new("text/event-stream") } }
  };

  private static HttpResponseMessage CatalogResponse(string id) => new(HttpStatusCode.OK) {
    Content = new StringContent(CatalogBody(id), Encoding.UTF8, "application/json")
  };

  private static async Task CloseAsync(ProviderManager manager, params Task?[] operations) {
    try {
      await Task.WhenAll(operations.OfType<Task>()).WaitAsync(TestTimeout);
    } catch (Exception) {
      // Join owned operations before disposing their provider transport.
    }
    await manager.ShutdownAsync().WaitAsync(TestTimeout);
    manager.Dispose();
  }
}
