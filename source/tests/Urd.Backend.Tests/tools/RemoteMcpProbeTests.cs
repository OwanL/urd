using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Urd.Core.Harness.Mcp;
using Xunit;

namespace Urd.Backend.Tests.Tools;

public sealed class RemoteMcpProbeTests {
  [Theory]
  [InlineData(RemoteMcpAuthentication.Automatic, null, null, null, null)]
  [InlineData(RemoteMcpAuthentication.Bearer, "bearer-secret", null, "Authorization", "Bearer bearer-secret")]
  [InlineData(RemoteMcpAuthentication.CustomHeader, "header-secret", "X-Api-Key", "X-Api-Key", "header-secret")]
  public async Task ListsToolsAndSendsConfiguredAuthentication(RemoteMcpAuthentication authentication, string? secret, string? headerName, string? expectedHeader, string? expectedValue) {
    await using var peer = await McpPeer.StartAsync();
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var result = await RemoteMcpProbe.ProbeAsync(new RemoteMcpProbeOptions {
      Endpoint = peer.Endpoint,
      Authentication = authentication,
      Secret = secret,
      HeaderName = headerName
    }, deadline.Token);

    Assert.True(result.Success, result.Error);
    Assert.Equal("Test MCP server", result.DisplayName);
    var tool = Assert.Single(result.Tools);
    Assert.Equal("lookup", tool.Name);
    Assert.Equal("Look up", tool.Title);
    Assert.Equal("Find an item", tool.Description);
    Assert.Contains(peer.Requests, request => request.Method == "initialize");
    Assert.Contains(peer.Requests, request => request.Method == "tools/list");
    if (expectedHeader is not null) {
      Assert.All(peer.Requests.Where(request => request.Method is "initialize" or "tools/list"),
        request => Assert.Equal(expectedValue, request.Headers[expectedHeader]));
    }
  }

  [Fact]
  public async Task ConnectsWithoutListingToolsWhenTheServerDoesNotOfferThem() {
    await using var peer = await McpPeer.StartAsync(offersTools: false);
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var result = await RemoteMcpProbe.ProbeAsync(new RemoteMcpProbeOptions { Endpoint = peer.Endpoint }, deadline.Token);
    Assert.True(result.Success, result.Error);
    Assert.Empty(result.Tools);
    Assert.DoesNotContain(peer.Requests, request => request.Method == "tools/list");
  }

  [Fact]
  public async Task InvalidEndpointDoesNotExposeCredentialsInError() {
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var result = await RemoteMcpProbe.ProbeAsync(new RemoteMcpProbeOptions {
      Endpoint = new Uri("ftp://user:password@example.invalid/mcp?token=query-secret"),
      Authentication = RemoteMcpAuthentication.Bearer,
      Secret = "bearer-secret"
    }, deadline.Token);

    Assert.False(result.Success);
    Assert.False(string.IsNullOrWhiteSpace(result.Error));
    Assert.DoesNotContain("password", result.Error, StringComparison.OrdinalIgnoreCase);
    Assert.DoesNotContain("query-secret", result.Error, StringComparison.OrdinalIgnoreCase);
    Assert.DoesNotContain("bearer-secret", result.Error, StringComparison.OrdinalIgnoreCase);
  }

  [Fact]
  public async Task DoesNotFollowRedirectWithCredentials() {
    await using var destination = await McpPeer.StartAsync();
    await using var redirect = await McpPeer.StartAsync(destination.Endpoint);
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var result = await RemoteMcpProbe.ProbeAsync(new RemoteMcpProbeOptions {
      Endpoint = redirect.Endpoint,
      Authentication = RemoteMcpAuthentication.CustomHeader,
      HeaderName = "X-Api-Key",
      Secret = "redirect-secret"
    }, deadline.Token);

    Assert.False(result.Success);
    Assert.NotEmpty(redirect.Requests);
    Assert.Empty(destination.Requests);
    Assert.DoesNotContain("redirect-secret", result.Error ?? "", StringComparison.Ordinal);
  }

  private sealed record Request(string? Method, NameValueCollection Headers);

  private sealed class McpPeer : IAsyncDisposable {
    private readonly WebApplication server;
    private readonly Uri? redirect;
    private readonly bool offersTools;

    private McpPeer(WebApplication server, Uri? redirect, bool offersTools) {
      this.server = server;
      this.redirect = redirect;
      this.offersTools = offersTools;
    }

    public static async Task<McpPeer> StartAsync(Uri? redirect = null, bool offersTools = true) {
      WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
      builder.WebHost.UseKestrelCore().ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
      var server = builder.Build();
      var peer = new McpPeer(server, redirect, offersTools);
      server.Run(peer.RespondAsync);
      try {
        await server.StartAsync();
        IServerAddressesFeature addresses = server.Services.GetRequiredService<IServer>()
          .Features.Get<IServerAddressesFeature>() ?? throw new InvalidOperationException("The MCP peer has no address.");
        peer.Endpoint = new Uri(new Uri(addresses.Addresses.Single()), "/mcp/");
        return peer;
      } catch {
        await server.DisposeAsync();
        throw;
      }
    }

    public Uri Endpoint { get; private set; } = null!;
    public ConcurrentQueue<Request> Requests { get; } = new();

    private async Task RespondAsync(HttpContext context) {
      string? method = null;
      JsonElement id = default;
      string protocolVersion = "2025-03-26";
      if (HttpMethods.IsPost(context.Request.Method)) {
        using JsonDocument document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
        JsonElement root = document.RootElement;
        method = root.GetProperty("method").GetString();
        if (root.TryGetProperty("id", out JsonElement requestId))
          id = requestId.Clone();
        if (method == "initialize" && root.GetProperty("params").TryGetProperty("protocolVersion", out JsonElement version))
          protocolVersion = version.GetString() ?? protocolVersion;
      }
      var headers = new NameValueCollection(StringComparer.OrdinalIgnoreCase);
      foreach (var header in context.Request.Headers)
        headers[header.Key] = header.Value.ToString();
      Requests.Enqueue(new Request(method, headers));
      if (redirect is not null) {
        context.Response.StatusCode = 302;
        context.Response.Headers["Location"] = redirect.AbsoluteUri;
      } else if (!HttpMethods.IsPost(context.Request.Method)) {
        context.Response.StatusCode = 405;
      } else if (id.ValueKind == JsonValueKind.Undefined) {
        context.Response.StatusCode = 202;
      } else if (method == "server/discover") {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id, error = new { code = -32601, message = "Method not found" } });
        context.Response.ContentType = "application/json";
        context.Response.ContentLength = body.Length;
        await context.Response.Body.WriteAsync(body, context.RequestAborted);
      } else {
        object result = method switch {
          "initialize" => new { protocolVersion, capabilities = offersTools ? (object)new { tools = new { } } : new { }, serverInfo = new { name = "test-server", title = "Test MCP server", version = "1.0" } },
          "tools/list" => new { tools = new[] { new { name = "lookup", title = "Look up", description = "Find an item", inputSchema = new { type = "object" } } } },
          _ => throw new InvalidOperationException($"Unexpected MCP method: {method}")
        };
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id, result });
        context.Response.ContentType = "application/json";
        context.Response.ContentLength = body.Length;
        await context.Response.Body.WriteAsync(body, context.RequestAborted);
      }
    }

    public ValueTask DisposeAsync() => server.DisposeAsync();
  }
}
