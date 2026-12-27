using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Urd.Backend.Tests.Support;
using Urd.Core.Storage;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class McpCommandTests {
  private const string Secret = "synthetic-mcp-command-secret";

  [Fact]
  public async Task ListPagesBriefSavedSummariesAndInspectReturnsCachedToolsWithoutSecrets() {
    if (!ProfileDiscovery.Supported)
      return;

    using var database = new TemporaryDatabase("urd-mcp-cli-list");
    Guid firstId = Guid.NewGuid();
    Guid secondId = Guid.NewGuid();
    string[] tools = Enumerable.Range(0, 130).Select(index => $"tool-{index}").ToArray();
    using (UrdStore store = TestStore.Open(database)) {
      Assert.True(store.McpServers.Save(new(firstId, "First server", "https://mcp.example/one", "bearerToken",
          tools, null, Secret, null), false));
      Assert.True(store.McpServers.Save(new(secondId, "Second server", "https://mcp.example/two", "customHeader",
          ["lookup"], "X-Token", Secret, null), false));
    }

    ServerOptions options = CliOptions(database);
    await using var server = new RunningServer(options);
    await server.WaitForReadyAsync();

    var (exit, output, error) = await RunAsync(options.DataRoot, ["mcp", "list", "--offset", "1", "--limit", "1"]);
    AssertCommandSucceeded(exit, output, error);
    Assert.DoesNotContain(Secret, output, StringComparison.Ordinal);
    using (JsonDocument list = JsonDocument.Parse(output)) {
      Assert.Equal(2, list.RootElement.GetProperty("total").GetInt32());
      Assert.Equal(1, list.RootElement.GetProperty("offset").GetInt32());
      Assert.Equal(1, list.RootElement.GetProperty("limit").GetInt32());
      JsonElement item = Assert.Single(list.RootElement.GetProperty("servers").EnumerateArray());
      Assert.Equal(secondId, item.GetProperty("id").GetGuid());
      Assert.Equal("Second server", item.GetProperty("name").GetString());
      Assert.Equal("customHeader", item.GetProperty("credentialKind").GetString());
      Assert.Equal(1, item.GetProperty("savedToolCount").GetInt32());
      Assert.False(list.RootElement.GetProperty("agentToolsPaused").GetBoolean());
      Assert.True(list.RootElement.TryGetProperty("credentialStorageAvailable", out _));
      Assert.False(item.TryGetProperty("savedTools", out _));
    }

    (exit, output, error) = await RunAsync(options.DataRoot, ["mcp", "inspect", firstId.ToString("D"), "--limit", "100"]);
    AssertCommandSucceeded(exit, output, error);
    Assert.DoesNotContain(Secret, output, StringComparison.Ordinal);
    using (JsonDocument inspect = JsonDocument.Parse(output)) {
      JsonElement root = inspect.RootElement;
      Assert.Equal(firstId, root.GetProperty("id").GetGuid());
      Assert.Equal("https://mcp.example/one", root.GetProperty("url").GetString());
      Assert.Equal("bearerToken", root.GetProperty("credentialKind").GetString());
      Assert.Equal(tools.Length, root.GetProperty("savedToolCount").GetInt32());
      Assert.Equal(tools.Take(100), root.GetProperty("savedTools").EnumerateArray().Select(tool => tool.GetString()).ToArray());
      Assert.True(root.GetProperty("hasMoreTools").GetBoolean());
    }
    (exit, output, error) = await RunAsync(options.DataRoot,
        ["mcp", "inspect", firstId.ToString("D"), "--offset", "100", "--limit", "100"]);
    AssertCommandSucceeded(exit, output, error);
    using (JsonDocument inspect = JsonDocument.Parse(output)) {
      Assert.Equal(tools.Skip(100), inspect.RootElement.GetProperty("savedTools").EnumerateArray()
          .Select(tool => tool.GetString()).ToArray());
      Assert.False(inspect.RootElement.GetProperty("hasMoreTools").GetBoolean());
    }

    (exit, _, error) = await RunAsync(options.DataRoot, ["mcp", "list", "--limit", "101"]);
    Assert.Equal(2, exit);
    Assert.Contains("limit of 1–100", error, StringComparison.Ordinal);
  }

  [Fact]
  public async Task VerboseStatusReportsMcpCredentialSupportAndAvailability() {
    if (!ProfileDiscovery.Supported)
      return;

    using var database = new TemporaryDatabase("urd-mcp-cli-capability");
    ServerOptions options = CliOptions(database);
    await using var server = new RunningServer(options);
    await server.WaitForReadyAsync();

    var (exit, output, error) = await RunAsync(options.DataRoot, ["status", "--verbose"]);
    AssertCommandSucceeded(exit, output, error);
    using JsonDocument status = JsonDocument.Parse(output);
    Assert.True(status.RootElement.GetProperty("mcpCredentialsSupported").GetBoolean());
    Assert.Equal("available", status.RootElement.GetProperty("credentialStorage").GetString());
  }

  [Fact]
  public async Task ProtectedSecretConnectStatusReconnectAndRemoveUseServerIds() {
    if (!ProfileDiscovery.Supported)
      return;

    using var database = new TemporaryDatabase("urd-mcp-cli-secret");
    await using var peer = await McpPeer.StartAsync();
    ServerOptions options = CliOptions(database);
    await using var server = new RunningServer(options);
    await server.WaitForReadyAsync();

    var (exit, output, error) = await RunAsync(options.DataRoot, ["mcp", "connect-secret", peer.Endpoint.AbsoluteUri]);
    Assert.Equal(2, exit);
    Assert.Contains("protected stdin", error, StringComparison.Ordinal);
    Assert.DoesNotContain(Secret, error, StringComparison.Ordinal);

    (exit, output, error) = await RunAsync(options.DataRoot, ["mcp", "connect-secret", peer.Endpoint.AbsoluteUri], new StringReader(Secret));
    AssertCommandSucceeded(exit, output, error);
    Assert.DoesNotContain(Secret, output, StringComparison.Ordinal);
    JsonElement started = Parse(output);
    Guid operationId = started.GetProperty("operationId").GetGuid();
    Guid serverId = started.GetProperty("serverId").GetGuid();
    JsonElement connected = await WaitForStatusAsync(options.DataRoot, operationId, "connected");
    await Task.Delay(25);
    Assert.Equal(serverId, connected.GetProperty("serverId").GetGuid());
    Assert.False(connected.TryGetProperty("authorizationUrl", out _));
    Assert.Contains(peer.Requests, request => request.Method == "initialize" && request.Authorization == $"Bearer {Secret}");

    (exit, output, error) = await RunAsync(options.DataRoot, ["mcp", "reconnect", serverId.ToString("D")]);
    AssertCommandSucceeded(exit, output, error);
    Assert.DoesNotContain(Secret, output, StringComparison.Ordinal);
    Guid reconnectId = Parse(output).GetProperty("operationId").GetGuid();
    Assert.Equal(serverId, Parse(output).GetProperty("serverId").GetGuid());
    await WaitForStatusAsync(options.DataRoot, reconnectId, "connected");

    (exit, output, error) = await RunAsync(options.DataRoot, ["mcp", "remove", serverId.ToString("D")]);
    AssertCommandSucceeded(exit, output, error);
    using (JsonDocument removed = JsonDocument.Parse(output))
      Assert.True(removed.RootElement.GetProperty("removed").GetBoolean());
    (exit, output, error) = await RunAsync(options.DataRoot, ["mcp", "list"]);
    AssertCommandSucceeded(exit, output, error);
    using (JsonDocument list = JsonDocument.Parse(output))
      Assert.Equal(0, list.RootElement.GetProperty("total").GetInt32());
  }

  [Fact]
  public async Task SignInUrlRequiresHandoffAndPendingAttemptCanBeCancelled() {
    if (!ProfileDiscovery.Supported)
      return;

    using var database = new TemporaryDatabase("urd-mcp-cli-handoff");
    await using var peer = await McpPeer.StartAsync(oauth: true);
    ServerOptions options = CliOptions(database);
    await using var server = new RunningServer(options);
    await server.WaitForReadyAsync();

    var (exit, output, error) = await RunAsync(options.DataRoot, ["mcp", "connect", peer.Endpoint.AbsoluteUri]);
    AssertCommandSucceeded(exit, output, error);
    Guid operationId = Parse(output).GetProperty("operationId").GetGuid();
    JsonElement waiting = await WaitForStatusAsync(options.DataRoot, operationId, "signIn");
    Assert.True(waiting.GetProperty("authorizationRequired").GetBoolean());
    Assert.False(waiting.TryGetProperty("authorizationUrl", out _));

    (exit, output, error) = await RunAsync(options.DataRoot, ["mcp", "handoff", operationId.ToString("D")]);
    AssertCommandSucceeded(exit, output, error);
    string authorizationUrl = Parse(output).GetProperty("authorizationUrl").GetString()!;
    Assert.StartsWith("http://127.0.0.1:", authorizationUrl, StringComparison.Ordinal);
    Assert.Contains("/authorize?", authorizationUrl, StringComparison.Ordinal);

    (exit, output, error) = await RunAsync(options.DataRoot, ["mcp", "cancel", operationId.ToString("D")]);
    AssertCommandSucceeded(exit, output, error);
    Assert.True(Parse(output).GetProperty("cancellationRequested").GetBoolean());
    JsonElement cancelled = await WaitForStatusAsync(options.DataRoot, operationId, "cancelled");
    Assert.Equal(waiting.GetProperty("serverId").GetGuid(), cancelled.GetProperty("serverId").GetGuid());
  }

  private static ServerOptions CliOptions(TemporaryDatabase database) {
    var options = RunningServer.OptionsFor(database);
    TestProfileOwner.PrepareForDiscovery(options.DataRoot);
    return options;
  }

  private static void AssertCommandSucceeded(int exit, string output, string error) {
    string Safe(string text) => text.Replace(Secret, "[redacted]", StringComparison.Ordinal);
    Assert.True(exit == 0 && error.Length == 0, $"Expected command exit code 0 with no stderr, got {exit}.{Environment.NewLine}"
        + $"stdout: {Safe(output)}{Environment.NewLine}stderr: {Safe(error)}");
  }

  private static async Task<(int Exit, string Output, string Error)> RunAsync(string root, string[] args,
      TextReader? input = null) {
    using var output = new StringWriter();
    using var error = new StringWriter();
    int exit = await ProfileCommand.RunAsync([.. args, "--data-root", root], output, error, input: input);
    return (exit, output.ToString(), error.ToString());
  }

  private static JsonElement Parse(string json) {
    using JsonDocument document = JsonDocument.Parse(json);
    return document.RootElement.Clone();
  }

  private static async Task<JsonElement> WaitForStatusAsync(string root, Guid id, string expected) {
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    while (true) {
      var (exit, output, error) = await RunAsync(root, ["mcp", "status", id.ToString("D")]);
      AssertCommandSucceeded(exit, output, error);
      JsonElement status = Parse(output);
      string state = status.GetProperty("state").GetString()!;
      if (state == expected)
        return status;
      Assert.DoesNotContain("failed", state, StringComparison.Ordinal);
      await Task.Delay(25, deadline.Token);
    }
  }

  private sealed record PeerRequest(string? Method, string? Authorization);

  private sealed class McpPeer : IAsyncDisposable {
    private readonly WebApplication server;
    private readonly bool oauth;

    private McpPeer(WebApplication server, bool oauth) {
      this.server = server;
      this.oauth = oauth;
    }

    internal Uri Endpoint { get; private set; } = null!;
    internal ConcurrentQueue<PeerRequest> Requests { get; } = new();

    internal static async Task<McpPeer> StartAsync(bool oauth = false) {
      var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
      builder.WebHost.UseKestrelCore().ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
      var server = builder.Build();
      var peer = new McpPeer(server, oauth);
      server.Run(peer.ServeAsync);
      await server.StartAsync();
      peer.Endpoint = new Uri(new Uri(server.Urls.Single()), "/mcp/");
      return peer;
    }

    private async Task ServeAsync(HttpContext context) {
      string path = context.Request.Path.Value ?? "/";
      string origin = Endpoint.GetLeftPart(UriPartial.Authority);
      if (oauth && path is not "/mcp/" and not "/mcp") {
        await ServeOAuthMetadataAsync(context, path, origin);
        return;
      }
      if (oauth) {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.Headers.WWWAuthenticate = $"Bearer resource_metadata=\"{origin}/.well-known/oauth-protected-resource/mcp\"";
        return;
      }
      if (context.Request.Method != HttpMethods.Post) {
        context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
        return;
      }

      using JsonDocument request = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
      JsonElement root = request.RootElement;
      string? method = root.GetProperty("method").GetString();
      JsonElement? id = root.TryGetProperty("id", out var requestId) ? requestId.Clone() : null;
      Requests.Enqueue(new(method, context.Request.Headers.Authorization));
      if (id is null) {
        context.Response.StatusCode = StatusCodes.Status202Accepted;
        return;
      }
      string version = root.TryGetProperty("params", out JsonElement parameters)
          && parameters.TryGetProperty("protocolVersion", out var protocolVersion)
          ? protocolVersion.GetString() ?? "2025-03-26" : "2025-03-26";
      object response = method switch {
        "server/discover" => new { jsonrpc = "2.0", id, error = new { code = -32601, message = "Method not found" } },
        "initialize" => new { jsonrpc = "2.0", id, result = new {
          protocolVersion = version, capabilities = new { tools = new { } },
          serverInfo = new { name = "test-server", title = "Test MCP server", version = "1.0" }
        } },
        "tools/list" => new { jsonrpc = "2.0", id, result = new { tools = new[] { new {
          name = "lookup", inputSchema = new { type = "object" }
        } } } },
        _ => throw new InvalidOperationException($"Unexpected MCP method: {method}")
      };
      byte[] body = JsonSerializer.SerializeToUtf8Bytes(response);
      context.Response.ContentType = "application/json";
      context.Response.ContentLength = body.Length;
      await context.Response.Body.WriteAsync(body, context.RequestAborted);
    }

    private async Task ServeOAuthMetadataAsync(HttpContext context, string path, string origin) {
      object? response = path switch {
        "/.well-known/oauth-protected-resource/mcp" or "/.well-known/oauth-protected-resource/mcp/" or
            "/.well-known/oauth-protected-resource" => new { resource = Endpoint.AbsoluteUri, authorization_servers = new[] { origin } },
        "/.well-known/oauth-authorization-server" or "/.well-known/openid-configuration" => new {
          issuer = origin, authorization_endpoint = origin + "/authorize", token_endpoint = origin + "/token",
          registration_endpoint = origin + "/register", response_types_supported = new[] { "code" },
          code_challenge_methods_supported = new[] { "S256" }, token_endpoint_auth_methods_supported = new[] { "none" }
        },
        "/register" => new { client_id = "test-client", token_endpoint_auth_method = "none" },
        _ => null
      };
      if (response is null) {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
      }
      context.Response.ContentType = "application/json";
      await context.Response.WriteAsJsonAsync(response, context.RequestAborted);
    }

    public async ValueTask DisposeAsync() {
      await server.StopAsync();
      await server.DisposeAsync();
    }
  }
}
