using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using Urd.Backend.Tests.Support;
using Urd.Core.Providers;
using Urd.Core.Preferences;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.Usage;
using Urd.Server;
using Xunit;
using static Urd.Backend.Tests.Support.HttpTest;

namespace Urd.Backend.Tests.Hosting;

// Exercises provider CRUD and explicit catalog refresh over the real local HTTP routes.
public sealed class ProviderRoutesTests {
  private const string Secret = "synthetic-provider-secret-do-not-return";
  private static readonly JsonSerializerOptions json = new(JsonSerializerDefaults.Web) {
    PropertyNameCaseInsensitive = false,
    Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
  };

  [Fact]
  public async Task ProviderCrudRefreshIsExplicitAndResponsesNeverExposeCredentials() {
    using var database = new TemporaryDatabase();
    var handler = new ScriptedOpenAIHandler("""
        {"object":"list","data":[{"id":"fixture-model","object":"model","created":1700000000,"owned_by":"fixture"}]}
        """, "application/json");
    await using var server = new RunningServer(RunningServer.OptionsFor(database),
        createProviders: (store, callbackUri) => new ProviderManager(store, callbackUri, handler));
    await server.WaitForReadyAsync();

    Assert.Empty(await GetAsync<ProviderConnection[]>(server.Client, "/api/providers"));
    ProviderConnection connection = await PostAsync<ProviderConnection>(server.Client, "/api/providers/custom",
        new CustomProviderSettings("Fixture", LlmApi.OpenAIResponses, new Uri("https://fixture.invalid/prefix/v1/"),
            AuthenticationMethod.ApiKey), HttpStatusCode.Created);
    Assert.Equal(ProviderRoute.Custom, connection.Route);
    Assert.Equal(connection, await GetAsync<ProviderConnection>(server.Client, PathFor(connection)));
    Assert.Equal(connection, Assert.Single(await GetAsync<ProviderConnection[]>(server.Client, "/api/providers")));
    Assert.Empty(await GetAsync<ProviderConnection[]>(server.Client, "/api/providers/available"));
    Assert.Empty(handler.Requests);

    ProviderCredentialStatus credentials = await PostAsync<ProviderCredentialStatus>(server.Client,
        PathFor(connection, "/api-key"), new { connection, apiKey = Secret });
    Assert.True(credentials.HasCredentials);
    Assert.Equal(connection,
        Assert.Single(await GetAsync<ProviderConnection[]>(server.Client, "/api/providers/available")));
    StoredProviderRow stored = Assert.Single(StoredProviders.Read(database));
    Assert.Null(stored.Credentials);
    Assert.NotNull(stored.CredentialsProtected);
    Assert.NotEmpty(stored.CredentialsProtected);
    Assert.Equal(-1, stored.CredentialsProtected.AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(Secret)));

    ProviderModelCatalog empty = await GetAsync<ProviderModelCatalog>(server.Client, PathFor(connection, "/models"));
    Assert.Null(empty.RefreshedAt);
    Assert.Empty(empty.Models);
    Assert.Empty(handler.Requests);

    string settingsPath = PathFor(connection, "/model-settings");
    Assert.Empty(await GetAsync<ModelSettings[]>(server.Client, settingsPath));
    var settings = new ModelSettings(connection.Id, "fixture-model", ModelFamily.OpenAI, true);
    Assert.Equal(settings, await PostAsync<ModelSettings>(server.Client, settingsPath, settings));
    Assert.Equal(settings, Assert.Single(await GetAsync<ModelSettings[]>(server.Client, settingsPath)));
    using HttpResponseMessage wrongIdentity = await SendAsync(server.Client, HttpMethod.Post, settingsPath,
        settings with { ConnectionId = Guid.NewGuid() }, HttpStatusCode.BadRequest);
    using HttpResponseMessage missingCapability = await SendAsync(server.Client, HttpMethod.Post, settingsPath,
        new { connectionId = connection.Id, modelId = "missing-capability", family = "other" }, HttpStatusCode.BadRequest);
    Assert.Empty(handler.Requests);

    ProviderModelCatalog refreshed = await PostAsync<ProviderModelCatalog>(server.Client,
        PathFor(connection, "/models/refresh"));
    Assert.NotNull(refreshed.RefreshedAt);
    Assert.Equal(new ProviderModel("fixture-model", "fixture-model", Family: ModelFamily.Other),
        Assert.Single(refreshed.Models));
    ScriptedOpenAIRequest request = Assert.Single(handler.Requests);
    Assert.Equal(HttpMethod.Get, request.Method);
    Assert.Equal("/prefix/v1/models", request.Uri.AbsolutePath);
    Assert.Equal($"Bearer {Secret}", request.Authorization);
    Assert.Equal(refreshed.Models, (await GetAsync<ProviderModelCatalog>(server.Client, PathFor(connection, "/models"))).Models);
    Assert.Single(handler.Requests);
    Assert.Equal(settings, Assert.Single(await GetAsync<ModelSettings[]>(server.Client, settingsPath)));

    ProviderConnection renamed = await PostAsync<ProviderConnection>(server.Client,
        PathFor(connection, "/rename"), new { name = "Renamed fixture", expectedName = connection.Name });
    using var staleRename = await SendAsync(server.Client, HttpMethod.Post, PathFor(connection, "/rename"),
        new { name = "Stale", expectedName = connection.Name }, HttpStatusCode.Conflict);
    Assert.Equal("Renamed fixture", renamed.Name);
    Assert.Equal(renamed, await GetAsync<ProviderConnection>(server.Client, PathFor(connection)));
    using (HttpResponseMessage removed = await SendAsync(server.Client, HttpMethod.Post,
        PathFor(connection, "/remove"), expected: HttpStatusCode.NoContent)) {
      Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
      Assert.Empty(await removed.Content.ReadAsByteArrayAsync());
    }
    Assert.Empty(await GetAsync<ProviderConnection[]>(server.Client, "/api/providers"));
    using (HttpResponseMessage missing = await SendAsync(server.Client, HttpMethod.Get, PathFor(connection),
        expected: HttpStatusCode.NotFound)) {
      Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
      Assert.Empty(await missing.Content.ReadAsByteArrayAsync());
    }
    Assert.Empty(StoredProviders.Read(database));
    Assert.Empty(StoredSessions.Read(database));
    Assert.Empty(StoredSubmissions.Read(database));
    Assert.Empty(StoredExecutions.Read(database));
  }

  [Fact]
  public async Task HealthIsBrowserGatedReadOnlyAndReportsQueuedRetriesWithoutCredentials() {
    using var database = new TemporaryDatabase();
    var handler = new ControlledProviderHandler((request, _) => {
      var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests) {
        RequestMessage = request, Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json")
      };
      response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMinutes(5));
      return Task.FromResult(response);
    });
    ProviderManager? manager = null;
    SessionStorage? sessions = null;
    await using var server = new RunningServer(RunningServer.OptionsForIsolatedWorkspace(database),
        createProviders: (store, callbackUri) => {
          sessions = store.Sessions;
          return manager = new ProviderManager(store, callbackUri, handler);
        });
    await server.WaitForReadyAsync();
    ProviderConnection connection = await PostAsync<ProviderConnection>(server.Client, "/api/providers/custom",
        new CustomProviderSettings("Health fixture", LlmApi.OpenAIResponses, new Uri("https://fixture.invalid/v1/"),
            AuthenticationMethod.ApiKey), HttpStatusCode.Created);
    await PostAsync<ProviderCredentialStatus>(server.Client, PathFor(connection, "/api-key"), new { connection, apiKey = Secret });

    using (HttpResponseMessage rejected = await server.Client.GetAsync("/api/providers/health"))
      Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
    using HttpResponseMessage created = await SendAsync(server.Client, HttpMethod.Post, "/api/sessions",
        expected: HttpStatusCode.Created);
    Guid sessionId = (await created.Content.ReadFromJsonAsync<JsonElement>(json)).GetProperty("sessionId").GetGuid();
    var submission = new UserMessageSubmission(Guid.NewGuid(), 0, "hello", TestLlmSelection.Create(connection, "fixture-model"));
    UserMessageReceipt receipt = await PostAsync<UserMessageReceipt>(server.Client,
        $"/api/sessions/{sessionId}/message-submissions", submission);
    Assert.Equal(MessageAcceptance.Accepted, receipt.Acceptance);
    using var timeout = new CancellationTokenSource(TestAsync.TestTimeout);
    while (manager!.ReadHealth(connection.Id).WaitingCount == 0)
      await Task.Delay(20, timeout.Token);

    int requests = handler.Requests.Count;
    using HttpResponseMessage first = await SendAsync(server.Client, HttpMethod.Get, "/api/providers/health");
    string payload = await first.Content.ReadAsStringAsync();
    Assert.DoesNotContain(Secret, payload, StringComparison.Ordinal);
    using var document = JsonDocument.Parse(payload);
    JsonElement health = Assert.Single(document.RootElement.EnumerateArray());
    Assert.Equal(connection.Id, health.GetProperty("id").GetGuid());
    Assert.Equal(connection.Name, health.GetProperty("name").GetString());
    Assert.Equal("down", health.GetProperty("state").GetString());
    Assert.Equal("rateLimited", health.GetProperty("reason").GetString());
    Assert.Equal(429, health.GetProperty("httpStatus").GetInt32());
    Assert.Equal(1, health.GetProperty("waitingCount").GetInt32());
    Assert.True(health.GetProperty("downForMs").GetInt64() >= 0);
    Assert.NotEqual(JsonValueKind.Null, health.GetProperty("downSince").ValueKind);
    Assert.NotEqual(JsonValueKind.Null, health.GetProperty("nextProbeAt").ValueKind);
    Assert.NotEqual(JsonValueKind.Null, health.GetProperty("queuedRetryAt").ValueKind);
    Assert.NotEqual(JsonValueKind.Null, health.GetProperty("outagePauseAt").ValueKind);
    Assert.False(health.GetProperty("probeEligible").GetBoolean());
    Assert.Empty(health.GetProperty("slowStreams").EnumerateArray());
    JsonElement affected = Assert.Single(health.GetProperty("affectedSessions").EnumerateArray());
    Assert.Equal(sessionId, affected.GetProperty("id").GetGuid());
    Assert.Equal(1, affected.GetProperty("agentCount").GetInt32());
    Assert.True(affected.GetProperty("retrying").GetBoolean());
    Assert.Equal(2, affected.GetProperty("retryAttempt").GetInt32());
    Guid child = Guid.NewGuid(), grandchild = Guid.NewGuid(), other = Guid.NewGuid();
    sessions!.CreateSubagent(child, sessionId, "child");
    sessions.CreateSubagent(grandchild, child, "grandchild");
    sessions.CreatePrimary(other);
    using IChatClient nested = manager.CreateChatClient(connection);
    using var cancellation = new CancellationTokenSource();
    Task<ChatResponse>[] queued = [Queue(child), Queue(grandchild), Queue(grandchild), Queue(other)];
    try {
      while (manager.ReadHealth(connection.Id).WaitingCount < 5)
        await Task.Delay(20, timeout.Token);
      JsonElement grouped = Assert.Single(await GetAsync<JsonElement[]>(server.Client, "/api/providers/health"));
      Assert.Equal(5, grouped.GetProperty("waitingCount").GetInt32());
      var groups = grouped.GetProperty("affectedSessions").EnumerateArray().ToDictionary(item => item.GetProperty("id").GetGuid());
      Assert.Equal(2, groups.Count);
      Assert.Equal(3, groups[sessionId].GetProperty("agentCount").GetInt32());
      Assert.True(groups[sessionId].GetProperty("retrying").GetBoolean());
      Assert.Equal(JsonValueKind.Null, groups[sessionId].GetProperty("retryAttempt").ValueKind);
      Assert.Equal(1, groups[other].GetProperty("agentCount").GetInt32());
      Assert.False(groups[other].GetProperty("retrying").GetBoolean());
      Assert.Equal(requests, handler.Requests.Count);
    } finally {
      await cancellation.CancelAsync();
      await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.WhenAll(queued).WaitAsync(TestAsync.TestTimeout));
    }

    Task<ChatResponse> Queue(Guid agent) => nested.GetResponseAsync([new(ChatRole.User, "queued")], new ChatOptions {
      ModelId = "fixture-model",
      AdditionalProperties = new() { [UsageContext.PropertyName] = new UsageContext(agent, null, "conversation") }
    }, cancellation.Token);
  }

  [Fact]
  public void RetryReasonsBelongToTheOwningChatAndAreShownOnce() {
    Guid primary = Guid.NewGuid(), child = Guid.NewGuid(), other = Guid.NewGuid();
    var owners = new Dictionary<Guid, Guid?> { [primary] = primary, [child] = primary, [other] = other };
    var projected = ProviderHealthRead.ProjectRetries([
      new(primary, "Server error"), new(child, "Server error"), new(child, "Connection lost"),
      new(other, "Server error"), new(Guid.NewGuid(), "Unowned")
    ], agent => owners.GetValueOrDefault(agent));

    Assert.Equal(3, projected.Length);
    Assert.Contains(new ProviderHealthRead.Retry(primary, "Server error"), projected);
    Assert.Contains(new ProviderHealthRead.Retry(primary, "Connection lost"), projected);
    Assert.Contains(new ProviderHealthRead.Retry(other, "Server error"), projected);
  }

  [Fact]
  public void SlowStreamsGroupByOwningPrimaryAndUseEarliestPause() {
    Guid primary = Guid.NewGuid(), child = Guid.NewGuid(), grandchild = Guid.NewGuid(), other = Guid.NewGuid();
    DateTimeOffset early = DateTimeOffset.UtcNow, later = early.AddMinutes(1);
    var streams = new[] {
      new ProviderHealthSlowStream(child, later),
      new ProviderHealthSlowStream(grandchild, early),
      new ProviderHealthSlowStream(child, early.AddMinutes(2)),
      new ProviderHealthSlowStream(other, later),
      new ProviderHealthSlowStream(Guid.NewGuid(), early)
    };
    var owners = new Dictionary<Guid, Guid?> {
      [child] = primary, [grandchild] = primary, [other] = other
    };

    ProviderHealthRead.SlowStream[] projected = ProviderHealthRead.ProjectSlowStreams(streams,
        agent => owners.GetValueOrDefault(agent));

    Assert.Equal(2, projected.Length);
    var groups = projected.ToDictionary(stream => stream.Id);
    Assert.Equal(new ProviderHealthRead.SlowStream(primary, 2, early), groups[primary]);
    Assert.Equal(new ProviderHealthRead.SlowStream(other, 1, later), groups[other]);
  }

  [Fact]
  public async Task DuplicateCatalogRefreshReturnsConflictWhileRefreshIsInFlight() {
    using var database = new TemporaryDatabase();
    var requestEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var handler = new ControlledProviderHandler(async (request, cancellationToken) => {
      requestEntered.TrySetResult();
      await release.Task.WaitAsync(cancellationToken);
      return new(HttpStatusCode.OK) {
        RequestMessage = request,
        Content = new StringContent("""
            {"object":"list","data":[{"id":"fixture-model","object":"model","created":1700000000,"owned_by":"fixture"}]}
            """, System.Text.Encoding.UTF8, "application/json")
      };
    });
    await using var server = new RunningServer(RunningServer.OptionsFor(database),
        createProviders: (store, callbackUri) => new ProviderManager(store, callbackUri, handler));
    await server.WaitForReadyAsync();
    ProviderConnection connection = await PostAsync<ProviderConnection>(server.Client, "/api/providers/custom",
        new CustomProviderSettings("Fixture", LlmApi.OpenAIResponses, new Uri("https://fixture.invalid/v1/"),
            AuthenticationMethod.None), HttpStatusCode.Created);
    string refreshPath = PathFor(connection, "/models/refresh");
    Task<HttpResponseMessage>? firstRefresh = null;
    try {
      firstRefresh = SendAsync(server.Client, HttpMethod.Post, $"{refreshPath}?waitForActive=true");
      await requestEntered.Task.WaitAsync(TestAsync.TestTimeout);

      using HttpResponseMessage duplicate = await SendAsync(server.Client, HttpMethod.Post, refreshPath,
          expected: HttpStatusCode.Conflict);
      using JsonDocument error = JsonDocument.Parse(await duplicate.Content.ReadAsStringAsync());
      Assert.Equal("catalogRefreshInProgress", error.RootElement.GetProperty("error").GetString());
      Assert.Single(handler.Requests);
    } finally {
      release.TrySetResult();
      if (firstRefresh is not null)
        using (HttpResponseMessage completed = await firstRefresh)
          Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
    }
  }

  [Fact]
  public async Task CopilotConnectionUsesBundledOAuthAndSignInExposesOnlyUserCodeUntilCancelled() {
    using var database = new TemporaryDatabase();
    var handler = new ScriptedOpenAIHandler($$"""
        {"device_code":"{{Secret}}","user_code":"ABCD-EFGH","verification_uri":"https://github.com/login/device",
        "expires_in":600,"interval":60}
        """, "application/json");
    await using var server = new RunningServer(RunningServer.OptionsFor(database),
        createProviders: (store, callbackUri) => new ProviderManager(store, callbackUri, handler));
    await server.WaitForReadyAsync();

    ProviderConnection connection = await PostAsync<ProviderConnection>(server.Client, "/api/providers/github-copilot",
        new { name = "GitHub Copilot" }, HttpStatusCode.Created);
    Assert.Equal(ProviderRoute.GitHubCopilot, connection.Route);
    Assert.Equal(AuthenticationMethod.OAuth, connection.Authentication);
    using var listed = await SendAsync(server.Client, HttpMethod.Get, PathFor(connection));
    JsonElement binding = await listed.Content.ReadFromJsonAsync<JsonElement>(json);
    Assert.Equal("gitHubCopilot", binding.GetProperty("route").GetString());
    Assert.Equal("GitHub Copilot", binding.GetProperty("name").GetString());

    using var started = await SendAsync(server.Client, HttpMethod.Post, PathFor(connection, "/sign-in"));
    JsonElement signIn = await started.Content.ReadFromJsonAsync<JsonElement>(json);
    ProviderSignIn typedSignIn = Assert.IsType<ProviderSignIn>(signIn.Deserialize<ProviderSignIn>(json));
    Assert.Equal(ProviderSignInStatus.Pending, typedSignIn.Status);
    Assert.Equal("ABCD-EFGH", typedSignIn.UserCode);
    Assert.Equal("pending", signIn.GetProperty("status").GetString());
    Assert.Equal("ABCD-EFGH", signIn.GetProperty("userCode").GetString());
    Assert.Equal("https://github.com/login/device", signIn.GetProperty("authorizationUrl").GetString());
    Assert.False(signIn.TryGetProperty("deviceCode", out _));
    ScriptedOpenAIRequest request = Assert.Single(handler.Requests);
    Assert.Equal($"client_id={GitHubCopilotAuthentication.DefaultClientId}&scope=read%3Auser", request.Body);
    Assert.Equal("https://github.com/login/device/code", request.Uri.AbsoluteUri);
    string signInPath = $"/api/providers/sign-ins/{signIn.GetProperty("id").GetGuid():D}";
    ProviderSignIn cancelled = await PostAsync<ProviderSignIn>(server.Client, $"{signInPath}/cancel");
    Assert.Equal(ProviderSignInStatus.Cancelled, cancelled.Status);
    Assert.Null(cancelled.UserCode);
    Assert.Null(cancelled.AuthorizationUrl);
  }

  [Fact]
  public async Task GoSignInUsesConsoleWithoutRevealingTheDeviceCredential() {
    using var database = new TemporaryDatabase();
    var handler = new ScriptedOpenAIHandler($$"""
        {"device_code":"{{Secret}}","user_code":"ABCD-EFGH","verification_uri":"/console/device",
         "expires_in":600,"interval":60}
        """, "application/json");
    await using var server = new RunningServer(RunningServer.OptionsFor(database),
        createProviders: (store, callback) => new ProviderManager(store, callback, handler));
    await server.WaitForReadyAsync();
    ProviderConnection connection = await PostAsync<ProviderConnection>(server.Client, "/api/providers/opencode-go",
        new { name = "Work" }, HttpStatusCode.Created);
    Assert.Equal(ProviderRoute.OpenCodeGo, connection.Route);
    Assert.Equal(AuthenticationMethod.OAuth, connection.Authentication);
    Assert.True(connection.IsOpenCodeGo);
    Assert.Equal("Work", connection.Name);
    using var started = await SendAsync(server.Client, HttpMethod.Post, PathFor(connection, "/sign-in"));
    string body = await started.Content.ReadAsStringAsync();
    Assert.DoesNotContain(Secret, body);
    ProviderSignIn signIn = JsonSerializer.Deserialize<ProviderSignIn>(body, json)!;
    Assert.Equal(ProviderSignInStatus.Pending, signIn.Status);
    Assert.Equal("ABCD-EFGH", signIn.UserCode);
    Assert.Equal("https://opencode.ai/console/device?user_code=ABCD-EFGH&client_id=urd", signIn.AuthorizationUrl?.AbsoluteUri);
    ProviderSignIn cancelled = await PostAsync<ProviderSignIn>(server.Client, $"/api/providers/sign-ins/{signIn.Id:D}/cancel");
    Assert.Equal(ProviderSignInStatus.Cancelled, cancelled.Status);
    Assert.Null(cancelled.UserCode);
    Assert.Null(cancelled.AuthorizationUrl);
    Assert.Equal("https://opencode.ai/console/auth/device/code", Assert.Single(handler.Requests).Uri.AbsoluteUri);
  }

  [Fact]
  public async Task OAuthCallbackClosesPageOnlyAfterSuccessfulSignIn() {
    using var database = new TemporaryDatabase();
    using var identity = new FakeOpenAIIdentity();
    await using var server = new RunningServer(RunningServer.OptionsFor(database),
        onReady: origin => identity.CallbackUri = new Uri(origin, "/auth/callback"),
        createProviders: (store, callbackUri) =>
            new ProviderManager(store, callbackUri, identity, FakeOpenAIIdentity.Issuer));
    await server.WaitForReadyAsync();
    ProviderConnection connection = await PostAsync<ProviderConnection>(server.Client, "/api/providers/chatgpt",
        new { name = "ChatGPT" }, HttpStatusCode.Created);

    ProviderSignIn success = await PostAsync<ProviderSignIn>(server.Client,
        PathFor(connection, "/sign-in"));
    string successCallback = await identity.AuthorizeAsync(success.AuthorizationUrl!);
    using (HttpResponseMessage completed = await SendAsync(server.Client, HttpMethod.Get,
        new Uri(successCallback).PathAndQuery)) {
      Assert.Equal("text/html", completed.Content.Headers.ContentType?.MediaType);
      Assert.Contains("window.close()", await completed.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    identity.Fault = "wrong-key";
    ProviderSignIn failed = await PostAsync<ProviderSignIn>(server.Client,
        PathFor(connection, "/sign-in"));
    string failedCallback = await identity.AuthorizeAsync(failed.AuthorizationUrl!);
    using (HttpResponseMessage rejected = await SendAsync(server.Client, HttpMethod.Get,
        new Uri(failedCallback).PathAndQuery)) {
      string content = await rejected.Content.ReadAsStringAsync();
      Assert.DoesNotContain("window.close()", content, StringComparison.Ordinal);
    }
  }

  [Fact]
  public async Task BucketSuggestionsRequireExplicitUnchangedConfirmation() {
    using var database = new TemporaryDatabase();
    var handler = new ScriptedOpenAIHandler("""
        {"object":"list","data":[
          {"id":"gpt-9-luna","object":"model","created":1700000000,"owned_by":"fixture"},
          {"id":"gpt-10-luna","object":"model","created":1700000000,"owned_by":"fixture"},
          {"id":"gpt-2.10-terra","object":"model","created":1700000000,"owned_by":"fixture"},
          {"id":"gpt-2.9-terra","object":"model","created":1700000000,"owned_by":"fixture"},
          {"id":"unrelated-sol","object":"model","created":1700000000,"owned_by":"fixture"}]}
        """, "application/json");
    await using var server = new RunningServer(RunningServer.OptionsFor(database),
        createProviders: (store, callbackUri) => new ProviderManager(store, callbackUri, handler));
    await server.WaitForReadyAsync();
    ProviderConnection connection = await PostAsync<ProviderConnection>(server.Client, "/api/providers/custom",
        new CustomProviderSettings("Fixture", LlmApi.OpenAIResponses, new Uri("https://fixture.invalid/v1/"),
            AuthenticationMethod.None), HttpStatusCode.Created);
    string path = PathFor(connection, "/bucket-suggestions");
    Assert.Empty((await GetAsync<BucketSuggestions>(server.Client, path)).Assignments);
    Assert.Empty(handler.Requests);
    await PostAsync<ProviderModelCatalog>(server.Client, PathFor(connection, "/models/refresh"));
    BucketSuggestions proposal = await GetAsync<BucketSuggestions>(server.Client, path);
    Assert.Equal(new[] { new BucketAssignment(ModelBucket.Small, "gpt-10-luna"),
        new BucketAssignment(ModelBucket.Medium, "gpt-2.10-terra") }, proposal.Assignments);
    UserPreferences before = await GetAsync<UserPreferences>(server.Client, "/api/preferences");
    Assert.Empty(before.ModelChoices.Small);
    Assert.Empty(before.ModelChoices.Medium);
    Assert.Single(handler.Requests);

    await PostAsync<UserPreferences>(server.Client, "/api/preferences/model-bucket/edit",
        new { bucket = ModelBucket.Small, expected = before.ModelChoices.Small, models = new[] { new ConfiguredModel(connection.Id, "manual") } });
    using var rejected = await SendAsync(server.Client, HttpMethod.Post, path, proposal, HttpStatusCode.Conflict);
    UserPreferences stale = await GetAsync<UserPreferences>(server.Client, "/api/preferences");
    Assert.Equal("manual", Assert.Single(stale.ModelChoices.Small).ModelId);
    Assert.Empty(stale.ModelChoices.Medium);
    BucketSuggestions revised = await GetAsync<BucketSuggestions>(server.Client, path);
    Assert.Equal(ModelBucket.Medium, Assert.Single(revised.Assignments).Bucket);
    using var confirmed = await SendAsync(server.Client, HttpMethod.Post, path, revised, HttpStatusCode.NoContent);
    UserPreferences saved = await GetAsync<UserPreferences>(server.Client, "/api/preferences");
    Assert.Equal("manual", Assert.Single(saved.ModelChoices.Small).ModelId);
    Assert.Equal("gpt-2.10-terra", Assert.Single(saved.ModelChoices.Medium).ModelId);
    using var replay = await SendAsync(server.Client, HttpMethod.Post, path, revised, HttpStatusCode.Conflict);
    using var malformed = await SendAsync(server.Client, HttpMethod.Post, path, new { connection }, HttpStatusCode.BadRequest);
  }

  [Fact]
  public async Task CustomProviderEditsRequireTheReviewedConnection() {
    using var database = new TemporaryDatabase();
    await using var server = new RunningServer(RunningServer.OptionsFor(database));
    await server.WaitForReadyAsync();
    var settings = new CustomProviderSettings("First", LlmApi.OpenAIResponses, new Uri("https://fixture.invalid/v1/"), AuthenticationMethod.None);
    var expected = await PostAsync<ProviderConnection>(server.Client, "/api/providers/custom", settings, HttpStatusCode.Created);
    string path = PathFor(expected, "/custom-settings");
    var saved = await PostAsync<ProviderConnection>(server.Client, path, new { expected, settings = settings with { Name = "Second" } });
    using var stale = await SendAsync(server.Client, HttpMethod.Post, path, new { expected, settings }, HttpStatusCode.Conflict);
    using var missing = await SendAsync(server.Client, HttpMethod.Post, path, new { settings }, HttpStatusCode.BadRequest);
    Assert.Equal(saved, await GetAsync<ProviderConnection>(server.Client, PathFor(expected)));
  }

  private static string PathFor(ProviderConnection connection, string suffix = "") => $"/api/providers/{connection.Id:D}{suffix}";

  private static async Task<T> GetAsync<T>(HttpClient client, string path) {
    using HttpResponseMessage response = await SendAsync(client, HttpMethod.Get, path);
    return Assert.IsType<T>(await response.Content.ReadFromJsonAsync<T>(json));
  }

  private static async Task<T> PostAsync<T>(HttpClient client, string path, object? body = null,
      HttpStatusCode expected = HttpStatusCode.OK) {
    using HttpResponseMessage response = await SendAsync(client, HttpMethod.Post, path, body, expected);
    T result = Assert.IsType<T>(await response.Content.ReadFromJsonAsync<T>(json));
    if (expected == HttpStatusCode.Created) {
      ProviderConnection connection = Assert.IsType<ProviderConnection>(result);
      Assert.Equal(PathFor(connection), response.Headers.Location?.OriginalString);
    }
    return result;
  }

  private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path,
      object? body = null, HttpStatusCode expected = HttpStatusCode.OK) {
    using var request = new HttpRequestMessage(method, path);
    request.Headers.Add("X-Urd-Client", "browser");
    if (method == HttpMethod.Post)
      request.Content = JsonContent.Create(body ?? new { }, options: json);
    HttpResponseMessage response = await client.SendAsync(request);
    Assert.Equal(expected, response.StatusCode);
    AssertPrivateResponse(response);
    string content = await response.Content.ReadAsStringAsync();
    Assert.DoesNotContain(Secret, content, StringComparison.Ordinal);
    Assert.DoesNotContain(Secret, response.Headers.ToString(), StringComparison.Ordinal);
    return response;
  }
}
