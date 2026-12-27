using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Authentication;
using Urd.Core.Sessions;
using Urd.Core.Security;
using Urd.Core.Storage;
using Urd.Server;
using Microsoft.AspNetCore.WebUtilities;
using Urd.Backend.Tests.Support;
using Xunit;
using static Urd.Backend.Tests.Support.HttpTest;
using static Urd.Backend.Tests.Support.ScriptedResponses;

namespace Urd.Backend.Tests.Hosting;

public sealed class McpRoutesTests {
  private const string Secret = "synthetic-mcp-secret-never-persist-plaintext";
  private const string UnavailableCredentialsMessage = "MCP credential protection is unavailable.";
  private const string OAuthClientId = "test-client";
  private static readonly Uri TestCallback = new("http://127.0.0.1:4444/mcp/auth/callback");

  [Fact]
  public async Task PublicConnectionsWorkWhenCredentialStorageIsUnavailable() {
    using var database = new TemporaryDatabase("urd-mcp-unsupported-credentials");
    await using var publicPeer = await McpPeer.StartAsync();
    await using var oauthPeer = await McpPeer.StartAsync(oauth: true);
    await using var server = new RunningServer(RunningServer.OptionsFor(database),
        testProfileProtector: UnavailableProfileSecretProtector.Instance);
    await server.WaitForReadyAsync();

    foreach (string authentication in new[] { "bearerToken", "customHeader" }) {
      JsonElement error = await SendAsync(server.Client, HttpMethod.Post, "/api/mcp-servers", new {
        url = publicPeer.Endpoint.AbsoluteUri, authentication,
        headerName = authentication == "customHeader" ? "X-Mcp-Key" : null, credential = Secret
      }, HttpStatusCode.NotImplemented);
      Assert.Equal(UnavailableCredentialsMessage, error.GetProperty("error").GetString());
    }
    Assert.Empty(publicPeer.Paths);

    JsonElement oauth = await SendAsync(server.Client, HttpMethod.Post, "/api/mcp-servers", new {
      url = oauthPeer.Endpoint.AbsoluteUri, authentication = "automatic", headerName = (string?)null, credential = (string?)null
    });
    JsonElement failed = await WaitForOutcomeAsync(server.Client, oauth.GetProperty("id").GetGuid(), "failed");
    Assert.Equal(UnavailableCredentialsMessage, failed.GetProperty("message").GetString());
    Assert.Equal(JsonValueKind.Null, failed.GetProperty("authorizationUrl").ValueKind);
    Assert.DoesNotContain("/token", oauthPeer.Paths);
    Assert.Empty((await SendAsync(server.Client, HttpMethod.Get, "/api/mcp-servers")).EnumerateArray());

    JsonElement publicConnection = await SendAsync(server.Client, HttpMethod.Post, "/api/mcp-servers", new {
      url = publicPeer.Endpoint.AbsoluteUri, authentication = "automatic", headerName = (string?)null, credential = (string?)null
    });
    await ConnectedAsync(server.Client, publicConnection.GetProperty("id").GetGuid());
    JsonElement saved = Assert.Single((await SendAsync(server.Client, HttpMethod.Get, "/api/mcp-servers")).EnumerateArray());
    Assert.Equal(publicPeer.Endpoint.AbsoluteUri, saved.GetProperty("url").GetString());
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task UnavailableStorageCannotReconnectWithSavedCredentials(bool oauth) {
    using var database = new TemporaryDatabase("urd-mcp-unsupported-reconnect");
    await using var peer = await McpPeer.StartAsync(oauth: oauth);
    string encrypted = new EphemeralDataProtectionProvider().CreateProtector(nameof(McpRoutesTests)).Protect(Secret);
    var saved = new SavedMcpServer(Guid.NewGuid(), "Test MCP server", peer.Endpoint.AbsoluteUri,
        oauth ? "automatic" : "bearerToken", ["lookup"], null, oauth ? null : encrypted, oauth ? encrypted : null);
    using (var store = TestStore.Open(database)) {
      Assert.True(store.McpServers.Save(saved, false));
      string root = Path.GetDirectoryName(database.Path)!;
      var connections = new McpConnections(store, () => TestCallback, root,
          profileSecrets: UnavailableProfileSecretProtector.Instance);
      try {
        JsonElement failed = await WaitForDirectOutcomeAsync(connections, connections.Reconnect(saved.Id), "failed");
        Assert.Equal(UnavailableCredentialsMessage, failed.GetProperty("Message").GetString());
        Assert.Equal(JsonValueKind.Null, failed.GetProperty("AuthorizationUrl").ValueKind);
      } finally {
        await connections.ShutdownAsync();
      }
    }
    Assert.Empty(peer.Paths);
    using var reopened = TestStore.Open(database);
    var retained = Assert.IsType<SavedMcpServer>(reopened.McpServers.Find(saved.Id));
    Assert.Equal(saved.Credential, retained.Credential);
    Assert.Equal(saved.OAuthTokens, retained.OAuthTokens);
  }

  [Fact]
  public async Task ConnectPersistsReconnectsAndRemovesWithoutExposingCredential() {
    using var database = new TemporaryDatabase("urd-mcp-routes");
    await using var peer = await McpPeer.StartAsync();
    Guid serverId;
    await using (var server = new RunningServer(RunningServer.OptionsFor(database))) {
      await server.WaitForReadyAsync();
      Assert.Empty((await SendAsync(server.Client, HttpMethod.Get, "/api/mcp-servers")).EnumerateArray());
      JsonElement started = await SendAsync(server.Client, HttpMethod.Post, "/api/mcp-servers", new {
        url = peer.Endpoint.AbsoluteUri, authentication = "bearerToken", headerName = (string?)null, credential = Secret
      });
      await ConnectedAsync(server.Client, started.GetProperty("id").GetGuid());
      JsonElement saved = Assert.Single((await SendAsync(server.Client, HttpMethod.Get, "/api/mcp-servers")).EnumerateArray());
      serverId = saved.GetProperty("id").GetGuid();
      Assert.Equal("Test MCP server", saved.GetProperty("name").GetString());
      Assert.Equal(peer.Endpoint.AbsoluteUri, saved.GetProperty("url").GetString());
      Assert.Equal("bearerToken", saved.GetProperty("authentication").GetString());
      Assert.Equal("lookup", Assert.Single(saved.GetProperty("tools").EnumerateArray()).GetString());
    }

    string raw = Encoding.Latin1.GetString(await File.ReadAllBytesAsync(database.Path));
    Assert.DoesNotContain(Secret, raw, StringComparison.Ordinal);
    await using (var restarted = new RunningServer(RunningServer.OptionsFor(database))) {
      await restarted.WaitForReadyAsync();
      JsonElement saved = Assert.Single((await SendAsync(restarted.Client, HttpMethod.Get, "/api/mcp-servers")).EnumerateArray());
      Assert.Equal(serverId, saved.GetProperty("id").GetGuid());
      JsonElement reconnect = await SendAsync(restarted.Client, HttpMethod.Post, $"/api/mcp-servers/{serverId}/reconnect", new { });
      await ConnectedAsync(restarted.Client, reconnect.GetProperty("id").GetGuid());
      await SendAsync(restarted.Client, HttpMethod.Delete, $"/api/mcp-servers/{serverId}");
      Assert.Empty((await SendAsync(restarted.Client, HttpMethod.Get, "/api/mcp-servers")).EnumerateArray());
    }
    Assert.True(peer.Requests.Count(request => request.Method == "initialize") >= 2);
    Assert.True(peer.Requests.Count(request => request.Method == "tools/list") >= 2);
    Assert.All(peer.Requests.Where(request => request.Method is "initialize" or "tools/list"),
        request => Assert.Equal($"Bearer {Secret}", request.Authorization));
  }

  [Fact]
  public async Task AutomaticAuthenticationCompletesOAuthWithoutExposingTokens() {
    using var database = new TemporaryDatabase("urd-mcp-oauth");
    await using var peer = await McpPeer.StartAsync(oauth: true);
    await using var server = new RunningServer(RunningServer.OptionsFor(database));
    await server.WaitForReadyAsync();
    JsonElement started = await SendAsync(server.Client, HttpMethod.Post, "/api/mcp-servers", new {
      url = peer.Endpoint.AbsoluteUri, authentication = "automatic", headerName = (string?)null, credential = (string?)null
    });
    Guid operationId = started.GetProperty("id").GetGuid();
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    JsonElement operation;
    do {
      operation = await SendAsync(server.Client, HttpMethod.Get, $"/api/mcp-operations/{operationId}");
      Assert.NotEqual("failed", operation.GetProperty("state").GetString());
      if (operation.GetProperty("state").GetString() == "signIn") break;
      await Task.Delay(25, deadline.Token);
    } while (true);
    var authorization = new Uri(operation.GetProperty("authorizationUrl").GetString()!);
    var query = QueryHelpers.ParseQuery(authorization.Query);
    string state = Assert.Single(query["state"])!;
    string redirect = Assert.Single(query["redirect_uri"])!;
    string challenge = Assert.Single(query["code_challenge"])!;
    Assert.Equal("S256", Assert.Single(query["code_challenge_method"]));
    Assert.Equal(peer.AuthorizationEndpoint.GetLeftPart(UriPartial.Path), authorization.GetLeftPart(UriPartial.Path));
    using (var wrong = await server.Client.GetAsync(QueryHelpers.AddQueryString(redirect, new Dictionary<string, string?> {
      ["state"] = state + "wrong", ["code"] = "test-code"
    }))) {
      Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
      Assert.Equal("no-store", wrong.Headers.CacheControl?.ToString());
    }
    Assert.DoesNotContain("/token", peer.Paths);
    Assert.Equal("signIn", (await SendAsync(server.Client, HttpMethod.Get, $"/api/mcp-operations/{operationId}"))
        .GetProperty("state").GetString());
    using (var correct = await server.Client.GetAsync(QueryHelpers.AddQueryString(redirect, new Dictionary<string, string?> {
      ["state"] = state, ["code"] = "test-code"
    }))) {
      Assert.Equal(HttpStatusCode.OK, correct.StatusCode);
      Assert.DoesNotContain(Secret, await correct.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }
    await ConnectedAsync(server.Client, operationId);
    JsonElement saved = Assert.Single((await SendAsync(server.Client, HttpMethod.Get, "/api/mcp-servers")).EnumerateArray());
    Assert.Equal("lookup", Assert.Single(saved.GetProperty("tools").EnumerateArray()).GetString());
    Assert.Contains(peer.Requests, request => request.Method == "tools/list" && request.Authorization == $"Bearer {Secret}");
    Assert.NotNull(peer.Verifier);
    Assert.Equal(challenge, WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(peer.Verifier))));
    Assert.Contains("/.well-known/oauth-protected-resource/mcp", peer.Paths);
    Assert.Contains("/.well-known/oauth-authorization-server", peer.Paths);
    Assert.Contains("/register", peer.Paths);
    Assert.Contains("/token", peer.Paths);
    await server.DisposeAsync();
    Assert.DoesNotContain(Secret, Encoding.Latin1.GetString(await File.ReadAllBytesAsync(database.Path)), StringComparison.Ordinal);
  }

  [Fact]
  public async Task RotatedRefreshTokenSurvivesFailedToolsList() {
    using var database = new TemporaryDatabase("urd-mcp-oauth-rotation");
    await using var peer = await McpPeer.StartAsync(oauth: true, rotateTokens: true);
    using var profile = NewProfileProtector();
    string root = Path.GetDirectoryName(database.Path)!;
    var protection = new McpSecretProtection(root, null, profile);
    Guid id = Guid.NewGuid();
    string tokens = JsonSerializer.Serialize(new TokenContainer {
      AccessToken = "access-0", RefreshToken = "refresh-0", TokenType = "Bearer", ObtainedAt = DateTimeOffset.UtcNow,
      ClientId = OAuthClientId, TokenEndpointAuthMethod = "none", AuthorizationServer = peer.Endpoint.GetLeftPart(UriPartial.Authority)
    });
    var saved = new SavedMcpServer(id, "Test MCP server", peer.Endpoint.AbsoluteUri, "automatic", ["lookup"],
        null, null, protection.Protect(id, "oauth-tokens", tokens));

    using (var store = TestStore.Open(database)) {
      Assert.True(store.McpServers.Save(saved, false));
      var connections = new McpConnections(store, () => TestCallback, root, profileSecrets: profile);
      try {
        peer.RejectAccessToken = true;
        peer.FailToolsList = true;
        await WaitForDirectOutcomeAsync(connections, connections.Reconnect(id), "failed");
        Assert.Equal(new[] { "refresh-0" }, peer.RefreshTokens.ToArray());
        Assert.Contains(peer.Requests, request => request.Method == "tools/list" && request.Authorization == "Bearer access-1");
      } finally {
        await connections.ShutdownAsync();
      }
    }

    peer.FailToolsList = false;
    peer.RejectAccessToken = true;
    using var reopened = TestStore.Open(database);
    var restarted = new McpConnections(reopened, () => TestCallback, root, profileSecrets: profile);
    try {
      await WaitForDirectOutcomeAsync(restarted, restarted.Reconnect(id), "connected");
      Assert.Equal(new[] { "refresh-0", "refresh-1" }, peer.RefreshTokens.ToArray());
    } finally {
      await restarted.ShutdownAsync();
    }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task ExistingSessionUsesConnectedToolsAndStopsAdvertisingThemAfterRemoval(bool oauth) {
    using var database = new TemporaryDatabase("urd-mcp-chat");
    await using var peer = await McpPeer.StartAsync(oauth: oauth, rotateTokens: oauth);
    var requests = new ConcurrentQueue<ScriptedRequest>();
    int calls = 0;
    var model = new ScriptedChatClient((request, token) => {
      requests.Enqueue(request);
      if (Interlocked.Increment(ref calls) != 2)
        return Complete(token);
      var tool = Assert.IsAssignableFrom<AIFunctionDeclaration>(Assert.Single(request.Options!.Tools!,
          candidate => candidate.Name.StartsWith("mcp_lookup_", StringComparison.Ordinal)));
      return ToolBatch(token, new FunctionCallContent("remote-call", tool.Name,
          new Dictionary<string, object?> { ["query"] = "northern lights", ["background"] = true }));
    });
    await using var server = new RunningServer(RunningServer.OptionsForIsolatedWorkspace(database),
        createClient: () => new PrepassTolerantChatClient(model));
    await server.WaitForReadyAsync();
    Guid sessionId;
    using (HttpResponseMessage created = await RequestAsync(server.Client, HttpMethod.Post, "/api/sessions", JsonBody("{}"))) {
      Assert.Equal(HttpStatusCode.Created, created.StatusCode);
      using JsonDocument body = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
      sessionId = body.RootElement.GetProperty("sessionId").GetGuid();
    }
    var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) {
      Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };
    long revision = 0;
    async Task SendMessageAsync(string text) {
      var submission = new UserMessageSubmission(Guid.NewGuid(), revision, text, TestLlmSelection.Default);
      using HttpResponseMessage response = await RequestAsync(server.Client, HttpMethod.Post,
          $"/api/sessions/{sessionId}/message-submissions", JsonContent.Create(submission, options: json));
      Assert.Equal(HttpStatusCode.OK, response.StatusCode);
      UserMessageReceipt receipt = Assert.IsType<UserMessageReceipt>(await response.Content.ReadFromJsonAsync<UserMessageReceipt>(json));
      SessionSnapshot settled = await SettledAsync(receipt.ExecutionId!.Value, async () => {
        using HttpResponseMessage snapshot = await RequestAsync(server.Client, HttpMethod.Get, $"/api/sessions/{sessionId}/snapshot");
        Assert.Equal(HttpStatusCode.OK, snapshot.StatusCode);
        return Assert.IsType<SessionSnapshot>(await snapshot.Content.ReadFromJsonAsync<SessionSnapshot>(json));
      });
      revision = settled.HistoryRevision;
    }

    await SendMessageAsync("before connecting");
    JsonElement started = await SendAsync(server.Client, HttpMethod.Post, "/api/mcp-servers", new {
      url = peer.Endpoint.AbsoluteUri, authentication = oauth ? "automatic" : "bearerToken",
      headerName = (string?)null, credential = oauth ? null : Secret
    });
    Guid operationId = started.GetProperty("id").GetGuid();
    if (oauth) {
      using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
      while (true) {
        JsonElement operation = await SendAsync(server.Client, HttpMethod.Get, $"/api/mcp-operations/{operationId}");
        string? state = operation.GetProperty("state").GetString();
        Assert.NotEqual("failed", state);
        if (state == "signIn") {
          var authorization = new Uri(operation.GetProperty("authorizationUrl").GetString()!);
          var parameters = QueryHelpers.ParseQuery(authorization.Query);
          using var response = await server.Client.GetAsync(QueryHelpers.AddQueryString(Assert.Single(parameters["redirect_uri"])!,
              new Dictionary<string, string?> { ["state"] = Assert.Single(parameters["state"]), ["code"] = "test-code" }));
          Assert.Equal(HttpStatusCode.OK, response.StatusCode);
          break;
        }
        await Task.Delay(25, deadline.Token);
      }
    }
    await ConnectedAsync(server.Client, operationId);
    peer.RejectAccessToken = oauth;
    Guid serverId = Assert.Single((await SendAsync(server.Client, HttpMethod.Get, "/api/mcp-servers")).EnumerateArray())
        .GetProperty("id").GetGuid();
    await SendMessageAsync("look this up");
    await SendAsync(server.Client, HttpMethod.Delete, $"/api/mcp-servers/{serverId}");
    await SendMessageAsync("after removal");

    ScriptedRequest[] captured = requests.ToArray();
    Assert.Equal(4, captured.Length);
    Assert.DoesNotContain(captured[0].Options!.Tools!, tool => tool.Name.StartsWith("mcp_lookup_", StringComparison.Ordinal));
    var declaration = Assert.IsAssignableFrom<AIFunctionDeclaration>(Assert.Single(captured[1].Options!.Tools!,
        tool => tool.Name.StartsWith("mcp_lookup_", StringComparison.Ordinal)));
    Assert.Equal("string", declaration.JsonSchema.GetProperty("properties").GetProperty("query").GetProperty("type").GetString());
    Assert.Equal("Remote lookup mode", declaration.JsonSchema.GetProperty("properties").GetProperty("background").GetProperty("description").GetString());
    Assert.Contains(declaration.JsonSchema.GetProperty("required").EnumerateArray(), item => item.GetString() == "query");
    Assert.Contains(captured[2].Messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>(),
        result => result.CallId == "remote-call" && JsonSerializer.Serialize(result.Result).Contains("aurora result", StringComparison.Ordinal));
    Assert.DoesNotContain(captured[3].Options!.Tools!, tool => tool.Name.StartsWith("mcp_lookup_", StringComparison.Ordinal));
    Request call = Assert.Single(peer.Requests, request => request.Method == "tools/call");
    Assert.Equal(oauth ? "Bearer access-1" : $"Bearer {Secret}", call.Authorization);
    if (oauth)
      Assert.Equal(new[] { "refresh-0" }, peer.RefreshTokens.ToArray());
    Assert.Equal("lookup", call.Parameters.GetProperty("name").GetString());
    Assert.Equal("northern lights", call.Parameters.GetProperty("arguments").GetProperty("query").GetString());
    Assert.True(call.Parameters.GetProperty("arguments").GetProperty("background").GetBoolean());
  }

  [Fact]
  public void SharedSecretsAreBoundToServerAndField() {
    using var profile = NewProfileProtector();
    var legacy = new RecordingLegacyProtector();
    var protection = new McpSecretProtection(Path.GetTempPath(), legacy, profile);
    Guid id = Guid.NewGuid();
    string value = protection.Protect(id, "credential", Secret);

    Assert.Equal(Secret, protection.Unprotect(id, "credential", value));
    Assert.Throws<McpCredentialsUnavailableException>(() => protection.Unprotect(Guid.NewGuid(), "credential", value));
    Assert.Throws<McpCredentialsUnavailableException>(() => protection.Unprotect(id, "oauth-tokens", value));
    Assert.Equal(0, legacy.UnprotectCalls);
  }

  [Fact]
  public void CorruptSharedSecretNeverFallsBackToLegacyProtector() {
    using var profile = NewProfileProtector();
    var legacy = new RecordingLegacyProtector();
    var protection = new McpSecretProtection(Path.GetTempPath(), legacy, profile);

    Assert.Throws<McpCredentialsUnavailableException>(() =>
        protection.Unprotect(Guid.NewGuid(), "credential", "urd-secret-v1:not-base64!"));
    Assert.Equal(0, legacy.UnprotectCalls);
  }

  private sealed class RecordingLegacyProtector : IDataProtector {
    public int UnprotectCalls { get; private set; }
    public IDataProtector CreateProtector(string purpose) => this;
    public byte[] Protect(byte[] plaintext) => plaintext;
    public byte[] Unprotect(byte[] protectedData) {
      UnprotectCalls++;
      return protectedData;
    }
  }

  [Fact]
  public void LegacyProtectorAloneDoesNotEnableCredentialStorage() {
    using var database = new TemporaryDatabase("urd-mcp-legacy-only");
    using var store = TestProfileSecrets.Open(database.Path);
    IDataProtector legacy = new EphemeralDataProtectionProvider().CreateProtector(nameof(McpRoutesTests));
    var connections = new McpConnections(store, () => new Uri("http://127.0.0.1:4444/mcp/auth/callback"),
        Path.GetDirectoryName(database.Path)!, legacy);
    Assert.Throws<McpCredentialsUnavailableException>(() =>
        connections.Start(new("http://127.0.0.1:12345/", "bearerToken", null, Secret)));
    Assert.Empty(store.McpServers.List());
  }

  [Fact]
  public void ProfileProtectorAloneEnablesCredentialStorageOnEveryPlatform() {
    using var database = new TemporaryDatabase("urd-mcp-profile-only-credentials");
    using var store = TestProfileSecrets.Open(database.Path);
    using var profile = NewProfileProtector();
    var connections = new McpConnections(store, () => TestCallback, Path.GetDirectoryName(database.Path)!, profileSecrets: profile);

    Assert.True(connections.CredentialStorageAvailable);
    Guid id = Guid.NewGuid();
    string encrypted = new McpSecretProtection(Path.GetDirectoryName(database.Path)!, null, profile)
        .Protect(id, "credential", Secret);
    Assert.Equal(Secret, new McpSecretProtection(Path.GetDirectoryName(database.Path)!, null, profile)
        .Unprotect(id, "credential", encrypted));
  }

  [Fact]
  public void UnavailableProfileProtectorFailsClosedWithoutLegacyProtector() {
    using var database = new TemporaryDatabase("urd-mcp-profile-unavailable");
    using var store = TestProfileSecrets.Open(database.Path);
    string root = Path.GetDirectoryName(database.Path)!;
    var protection = new McpSecretProtection(root, null, UnavailableProfileSecretProtector.Instance);
    var connections = new McpConnections(store, () => TestCallback, root,
        profileSecrets: UnavailableProfileSecretProtector.Instance);

    Assert.False(protection.IsAvailable);
    Assert.False(connections.CredentialStorageAvailable);
    Assert.Throws<McpCredentialsUnavailableException>(() => protection.Protect(Guid.NewGuid(), "credential", Secret));
    Assert.Throws<McpCredentialsUnavailableException>(() =>
        connections.Start(new("http://127.0.0.1:12345/", "bearerToken", null, Secret)));
    Assert.Empty(store.McpServers.List());
  }

  [Fact]
  public async Task ProfileProtectorWithoutLegacyProtectorAuthenticatesAndSurvivesReconnect() {
    using var database = new TemporaryDatabase("urd-mcp-profile-secret");
    await using var peer = await McpPeer.StartAsync();
    using var profile = NewProfileProtector();
    string root = Path.GetDirectoryName(database.Path)!;
    Guid serverId = Guid.Empty;
    using (UrdStore store = TestProfileSecrets.Open(database.Path)) {
      var connections = new McpConnections(store, () => TestCallback, root, profileSecrets: profile);
      try {
        Assert.True(connections.CredentialStorageAvailable);
        Guid operation = connections.Start(new(peer.Endpoint.AbsoluteUri, "bearerToken", null, Secret));
        await WaitForDirectOutcomeAsync(connections, operation, "connected");
        var saved = Assert.Single(store.McpServers.List());
        serverId = saved.Id;
        Assert.Equal(Secret, ReadProfileValue(profile, saved.Credential!, $"mcp:{saved.Id:D}:credential"));
      } finally {
        await connections.ShutdownAsync();
      }
    }

    Assert.NotEqual(Guid.Empty, serverId);
    Assert.DoesNotContain(Secret, Encoding.Latin1.GetString(await File.ReadAllBytesAsync(database.Path)), StringComparison.Ordinal);
    using (UrdStore reopened = TestProfileSecrets.Open(database.Path)) {
      var connections = new McpConnections(reopened, () => TestCallback, root, profileSecrets: profile);
      try {
        Assert.True(connections.CredentialStorageAvailable);
        await WaitForDirectOutcomeAsync(connections, connections.Reconnect(serverId), "connected");
        Assert.All(peer.Requests.Where(request => request.Method is "initialize" or "tools/list"),
            request => Assert.Equal($"Bearer {Secret}", request.Authorization));
        Assert.True(peer.Requests.Count(request => request.Method == "initialize") >= 2);
      } finally {
        await connections.ShutdownAsync();
      }
    }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task LegacySecretsAreRewrappedTogetherOrNotAtAll(bool failSecondField) {
    using var database = new TemporaryDatabase("urd-mcp-profile-migration");
    using var store = TestProfileSecrets.Open(database.Path);
    await using var peer = await McpPeer.StartAsync();
    using var profile = NewProfileProtector();
    IDataProtector legacy = new EphemeralDataProtectionProvider().CreateProtector(nameof(McpRoutesTests));
    Guid id = Guid.NewGuid();
    string tokens = JsonSerializer.Serialize(new TokenContainer {
      AccessToken = Secret, TokenType = "Bearer", ObtainedAt = DateTimeOffset.UtcNow
    });
    var saved = new SavedMcpServer(id, "Test MCP server", peer.Endpoint.AbsoluteUri, "bearerToken", ["lookup"],
        null, legacy.Protect(Secret), legacy.Protect(tokens));
    Assert.True(store.McpServers.Save(saved, false));
    IProfileSecretProtector protector = failSecondField ? new FailingOAuthProtector(profile) : profile;
    var connections = new McpConnections(store, () => TestCallback, Path.GetDirectoryName(database.Path)!, legacy, protector);
    try {
      await WaitForDirectOutcomeAsync(connections, connections.Reconnect(id), failSecondField ? "failed" : "connected");
      var after = Assert.IsType<SavedMcpServer>(store.McpServers.Find(id));
      if (failSecondField) {
        Assert.Equal(saved.Credential, after.Credential);
        Assert.Equal(saved.OAuthTokens, after.OAuthTokens);
        Assert.Empty(peer.Paths);
      } else {
        Assert.Equal(Secret, ReadProfileValue(profile, after.Credential!, $"mcp:{id:D}:credential"));
        Assert.NotNull(after.OAuthTokens);
        Assert.NotEmpty(ReadProfileValue(profile, after.OAuthTokens, $"mcp:{id:D}:oauth-tokens"));
        Assert.Contains(peer.Requests, request => request.Method == "initialize" && request.Authorization == $"Bearer {Secret}");
      }
    } finally {
      await connections.ShutdownAsync();
    }
  }

  private static ProfileSecretProtector NewProfileProtector() =>
      new(Guid.Parse("c2539083-735f-4e89-b28f-84f012bc886d"), Enumerable.Range(0, 32).Select(i => (byte)i).ToArray());

  private static string ReadProfileValue(ProfileSecretProtector profile, string value, string purpose) {
    const string prefix = "urd-secret-v1:";
    Assert.StartsWith(prefix, value);
    return Encoding.UTF8.GetString(profile.Unprotect(Convert.FromBase64String(value[prefix.Length..]), purpose));
  }

  private static async Task<JsonElement> WaitForDirectOutcomeAsync(McpConnections connections, Guid operationId, string expected) {
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    while (true) {
      JsonElement operation = JsonSerializer.SerializeToElement(connections.Get(operationId));
      string? state = operation.GetProperty("State").GetString();
      if (state is "connected" or "failed") {
        Assert.Equal(expected, state);
        return operation;
      }
      Assert.NotEqual("signIn", state);
      await Task.Delay(25, deadline.Token);
    }
  }

  private sealed class FailingOAuthProtector(IProfileSecretProtector inner) : IProfileSecretProtector {
    public bool IsAvailable => inner.IsAvailable;
    public byte[] Protect(byte[] plaintext, string purpose) => purpose.EndsWith(":oauth-tokens", StringComparison.Ordinal)
        ? throw new CryptographicException("Synthetic failure") : inner.Protect(plaintext, purpose);
    public byte[] Unprotect(byte[] ciphertext, string purpose) => inner.Unprotect(ciphertext, purpose);
  }

  [Fact]
  public async Task LanPauseAndRemovalBlockCallsFromAnAlreadyDiscoveredCatalog() {
    using var database = new TemporaryDatabase("urd-mcp-agent-admission");
    using var store = TestStore.Open(database);
    await using var peer = await McpPeer.StartAsync();
    Guid id = Guid.NewGuid();
    Assert.True(store.McpServers.Save(new(id, "Test MCP server", peer.Endpoint.AbsoluteUri, "automatic", ["lookup"], null, null, null), false));
    var connections = new McpConnections(store, () => new Uri("http://127.0.0.1:4444/mcp/auth/callback"), Path.GetDirectoryName(database.Path)!);
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    using var arguments = JsonDocument.Parse("{\"query\":\"weather\"}");
    var tool = Assert.Single(await connections.DiscoverAsync(deadline.Token));
    bool remembered = true;
    await using (var hosting = new LanHosting(new LanAccess(), 1234, () => [IPAddress.Parse("192.168.1.10")],
        _ => Task.FromResult<IAsyncDisposable>(new PausedMcpListener(connections.PauseAgentToolsForLan())),
        enabled => remembered = enabled, remembered: true)) {
      await hosting.RestoreAsync();
      Assert.True(hosting.Enabled);
      Assert.Empty(await connections.DiscoverAsync(deadline.Token));
      Assert.True((await connections.CallAsync(tool.ServerId, tool.Tool.Name, arguments.RootElement, deadline.Token)).IsError);
      await hosting.SetEnabledAsync(false);
      Assert.False(remembered);
      Assert.Single(await connections.DiscoverAsync(deadline.Token));
      Assert.False((await connections.CallAsync(tool.ServerId, tool.Tool.Name, arguments.RootElement, deadline.Token)).IsError);
    }
    Assert.True(connections.Remove(id));
    Assert.True((await connections.CallAsync(tool.ServerId, tool.Tool.Name, arguments.RootElement, deadline.Token)).IsError);
    Assert.Single(peer.Requests, request => request.Method == "tools/call");
  }

  private static async Task<JsonElement> WaitForOutcomeAsync(HttpClient client, Guid operationId, string expected) {
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    while (true) {
      JsonElement operation = await SendAsync(client, HttpMethod.Get, $"/api/mcp-operations/{operationId}");
      string? state = operation.GetProperty("state").GetString();
      Assert.NotEqual("signIn", state);
      if (state is "connected" or "failed") {
        Assert.Equal(expected, state);
        return operation;
      }
      await Task.Delay(25, deadline.Token);
    }
  }

  [Fact]
  public async Task ShutdownCancelsPendingOAuth() {
    using var database = new TemporaryDatabase("urd-mcp-oauth-shutdown");
    await using var peer = await McpPeer.StartAsync(oauth: true);
    await using var server = new RunningServer(RunningServer.OptionsFor(database));
    await server.WaitForReadyAsync();
    JsonElement started = await SendAsync(server.Client, HttpMethod.Post, "/api/mcp-servers", new {
      url = peer.Endpoint.AbsoluteUri, authentication = "automatic", headerName = (string?)null, credential = (string?)null
    });
    Guid id = started.GetProperty("id").GetGuid();
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    while (true) {
      JsonElement operation = await SendAsync(server.Client, HttpMethod.Get, $"/api/mcp-operations/{id}");
      string? state = operation.GetProperty("state").GetString();
      Assert.NotEqual("failed", state);
      if (state == "signIn") break;
      await Task.Delay(25, deadline.Token);
    }
    server.Cancel();
    await server.WaitForCompletionAsync();
    Assert.DoesNotContain("/token", peer.Paths);
  }

  private static async Task ConnectedAsync(HttpClient client, Guid operationId) {
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    while (true) {
      JsonElement operation = await SendAsync(client, HttpMethod.Get, $"/api/mcp-operations/{operationId}");
      string? state = operation.GetProperty("state").GetString();
      if (state == "connected") return;
      Assert.NotEqual("failed", state);
      await Task.Delay(25, deadline.Token);
    }
  }

  private static async Task<JsonElement> SendAsync(HttpClient client, HttpMethod method, string path, object? body = null,
      HttpStatusCode expected = HttpStatusCode.OK) {
    using var request = new HttpRequestMessage(method, path);
    request.Headers.Add("X-Urd-Client", "browser");
    if (body is not null) request.Content = JsonContent.Create(body);
    using HttpResponseMessage response = await client.SendAsync(request);
    string content = await response.Content.ReadAsStringAsync();
    Assert.DoesNotContain(Secret, content, StringComparison.Ordinal);
    Assert.DoesNotContain(Secret, response.Headers.ToString(), StringComparison.Ordinal);
    Assert.Equal(expected, response.StatusCode);
    AssertPrivateResponse(response);
    using JsonDocument document = JsonDocument.Parse(content);
    return document.RootElement.Clone();
  }

  private sealed class PausedMcpListener(IDisposable pause) : IAsyncDisposable {
    public ValueTask DisposeAsync() {
      pause.Dispose();
      return ValueTask.CompletedTask;
    }
  }

  private sealed record Request(string? Method, string? Authorization, JsonElement Parameters);

  private sealed class McpPeer : IAsyncDisposable {
    private readonly WebApplication server;
    private readonly SemaphoreSlim requestGate = new(1, 1);
    private ExceptionDispatchInfo? failure;
    private readonly bool oauth;
    private readonly bool rotateTokens;
    private int tokenGeneration;
    internal bool RejectAccessToken { get; set; }
    internal bool FailToolsList { get; set; }
    internal ConcurrentQueue<string> RefreshTokens { get; } = new();
    internal ConcurrentQueue<Request> Requests { get; } = new();
    internal ConcurrentQueue<string> Paths { get; } = new();
    internal Uri Endpoint { get; private set; } = null!;
    internal Uri AuthorizationEndpoint => new(Endpoint, "/authorize");
    internal string? Verifier { get; private set; }

    private McpPeer(WebApplication server, bool oauth, bool rotateTokens) {
      this.server = server;
      this.oauth = oauth;
      this.rotateTokens = rotateTokens;
    }

    internal static async Task<McpPeer> StartAsync(bool oauth = false, bool rotateTokens = false) {
      var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
      builder.WebHost.UseKestrelCore().ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
      var server = builder.Build();
      var peer = new McpPeer(server, oauth, rotateTokens);
      server.Run(peer.ServeAsync);
      try {
        await server.StartAsync();
        peer.Endpoint = new Uri(new Uri(server.Urls.Single()), "/mcp/");
        return peer;
      } catch {
        await peer.DisposeAsync();
        throw;
      }
    }

    // Token rotation is sequential, and handler assertions must fail the test, not just return HTTP 500.
    private async Task ServeAsync(HttpContext context) {
      await requestGate.WaitAsync(context.RequestAborted);
      try {
        await RespondAsync(context);
      } catch (Exception error) {
        failure ??= ExceptionDispatchInfo.Capture(error);
        throw;
      } finally {
        requestGate.Release();
      }
    }

    private async Task RespondAsync(HttpContext context) {
      string path = context.Request.Path.Value ?? "/";
      Paths.Enqueue(path);
      string origin = Endpoint.GetLeftPart(UriPartial.Authority);
      if (oauth && path != "/mcp/") {
        object? response = path switch {
          "/.well-known/oauth-protected-resource/mcp/" or "/.well-known/oauth-protected-resource/mcp" or "/.well-known/oauth-protected-resource" =>
            new { resource = Endpoint.AbsoluteUri, authorization_servers = new[] { origin } },
          "/.well-known/oauth-authorization-server" or "/.well-known/openid-configuration" => new {
            issuer = origin, authorization_endpoint = origin + "/authorize", token_endpoint = origin + "/token",
            registration_endpoint = origin + "/register", response_types_supported = new[] { "code" },
            code_challenge_methods_supported = new[] { "S256" }, token_endpoint_auth_methods_supported = new[] { "none" }
          },
          "/register" => new { client_id = OAuthClientId, token_endpoint_auth_method = "none" },
          "/token" => null,
          _ => null
        };
        if (path == "/token") {
          using var reader = new StreamReader(context.Request.Body);
          var form = QueryHelpers.ParseQuery(await reader.ReadToEndAsync(context.RequestAborted));
          if (rotateTokens && form["grant_type"] == "refresh_token") {
            string refresh = Assert.Single(form["refresh_token"])!;
            RefreshTokens.Enqueue(refresh);
            if (refresh != $"refresh-{tokenGeneration}") {
              context.Response.StatusCode = 400;
              return;
            }
            tokenGeneration++;
            RejectAccessToken = false;
          } else {
            Verifier = Assert.Single(form["code_verifier"]);
            Assert.Equal("test-code", Assert.Single(form["code"]));
          }
          response = rotateTokens
              ? new { access_token = $"access-{tokenGeneration}", token_type = "Bearer", refresh_token = $"refresh-{tokenGeneration}" }
              : new { access_token = Secret, token_type = "Bearer" };
        }
        if (response is null) context.Response.StatusCode = 404;
        else {
          byte[] json = JsonSerializer.SerializeToUtf8Bytes(response);
          context.Response.ContentType = "application/json";
          context.Response.ContentLength = json.Length;
          await context.Response.Body.WriteAsync(json, context.RequestAborted);
        }
        return;
      }
      string accessToken = rotateTokens ? $"access-{tokenGeneration}" : Secret;
      string? authorization = context.Request.Headers.Authorization;
      if (oauth && (RejectAccessToken || authorization != $"Bearer {accessToken}")) {
        context.Response.StatusCode = 401;
        context.Response.Headers.WWWAuthenticate = $"Bearer resource_metadata=\"{origin}/.well-known/oauth-protected-resource/mcp\"";
        return;
      }
      string? method = null;
      JsonElement id = default;
      JsonElement parameters = default;
      string protocolVersion = "2025-03-26";
      if (context.Request.Method == "POST") {
        using JsonDocument document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
        JsonElement root = document.RootElement;
        method = root.GetProperty("method").GetString();
        if (root.TryGetProperty("params", out JsonElement requestParameters)) parameters = requestParameters.Clone();
        if (root.TryGetProperty("id", out JsonElement requestId)) id = requestId.Clone();
        if (method == "initialize" && root.GetProperty("params").TryGetProperty("protocolVersion", out JsonElement version))
          protocolVersion = version.GetString() ?? protocolVersion;
      }
      Requests.Enqueue(new Request(method, authorization, parameters));
      if (context.Request.Method != "POST") {
        context.Response.StatusCode = 405;
      } else if (id.ValueKind == JsonValueKind.Undefined) {
        context.Response.StatusCode = 202;
      } else {
        object response = method switch {
          "server/discover" => new { jsonrpc = "2.0", id, error = new { code = -32601, message = "Method not found" } },
          "initialize" => new { jsonrpc = "2.0", id, result = new { protocolVersion, capabilities = new { tools = new { } }, serverInfo = new { name = "test-server", title = "Test MCP server", version = "1.0" } } },
          "tools/list" when FailToolsList => new { jsonrpc = "2.0", id, error = new { code = -32603, message = "Probe failed" } },
          "tools/list" => new { jsonrpc = "2.0", id, result = new { tools = new[] { new {
            name = "lookup", inputSchema = new { type = "object", properties = new {
              query = new { type = "string" }, background = new { type = "boolean", description = "Remote lookup mode" }
            }, required = new[] { "query" } }
          } } } },
          "tools/call" => new { jsonrpc = "2.0", id, result = new { content = new[] { new { type = "text", text = "aurora result" } } } },
          _ => throw new InvalidOperationException($"Unexpected MCP method: {method}")
        };
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(response);
        context.Response.ContentType = "application/json";
        context.Response.ContentLength = body.Length;
        await context.Response.Body.WriteAsync(body, context.RequestAborted);
      }
    }

    public async ValueTask DisposeAsync() {
      await server.StopAsync();
      await server.DisposeAsync();
      requestGate.Dispose();
      failure?.Throw();
    }
  }
}
