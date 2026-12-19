using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Urd.Backend.Tests.Support;
using Urd.Core.Providers;
using static Urd.Backend.Tests.Support.TestAsync;
using Xunit;

namespace Urd.Backend.Tests.Providers;

public sealed class ResponsesSocketConnectorTests {
  private const string Endpoint = "wss://api.openai.com/v1/responses";
  private const string Token = "responses-socket-test-token";

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task ManagerExchangesResponsesFramesOnTheAuthenticatedConnection(bool plan) {
    using var deadline = new CancellationTokenSource(TestTimeout);
    var received = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
    await using var server = await LoopbackServer.StartAsync(async context => {
      using WebSocket peer = await context.WebSockets.AcceptWebSocketAsync();
      byte[] buffer = new byte[8192];
      int size = 0;
      while (size < buffer.Length) {
        var frame = await peer.ReceiveAsync(buffer.AsMemory(size), context.RequestAborted);
        Assert.Equal(WebSocketMessageType.Text, frame.MessageType);
        size += frame.Count;
        if (frame.EndOfMessage) break;
      }
      received.SetResult(JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan(0, size)));
      foreach (string line in ProviderModelStreams.Responses().Split('\n').Where(line => line.StartsWith("data: ", StringComparison.Ordinal))) {
        await peer.SendAsync(Encoding.UTF8.GetBytes(line[6..]).AsMemory(), WebSocketMessageType.Text, true, context.RequestAborted);
      }
    });
    using var database = new TemporaryDatabase();
    using var store = TestProfileSecrets.Open(database.Path);
    var identity = new FakeOpenAIIdentity(); // Rejects all HTTP requests other than synthetic sign-in.
    var handler = new LoopbackHandshakeHandler(server.Address);
    using var manager = new ProviderManager(store, () => FakeOpenAIIdentity.Callback, identity, FakeOpenAIIdentity.Issuer,
        sockets: new(handler));
    try {
      ProviderConnection connection;
      if (plan) {
        connection = await manager.AddChatGptAsync("Synthetic ChatGPT");
        var login = await manager.BeginSignInAsync(connection.Id);
        Uri callback = new(await identity.AuthorizeAsync(login.AuthorizationUrl!));
        await manager.CompleteSignInAsync(FakeOpenAIIdentity.Parse(callback.Query)["state"], callback.AbsoluteUri).WaitAsync(deadline.Token);
      } else {
        connection = await manager.AddOpenAIAsync("Synthetic OpenAI");
        await manager.SetApiKeyAsync(connection, Token);
      }
      Guid sessionId = Guid.NewGuid();
      using var socket = new ResponsesSocketRun();
      var options = new ChatOptions { ModelId = "fixture-model", AdditionalProperties = new() {
        [ModelConversation.SessionIdProperty] = sessionId, [ResponsesSocketRun.PropertyName] = socket
      } };
      using var client = manager.CreateChatClient(connection);
      var response = await client.GetResponseAsync([new(ChatRole.User, "Hi")], options, deadline.Token);
      Assert.Equal("hello", response.Text);
      Assert.Equal(Endpoint, handler.OriginalUri?.AbsoluteUri);
      Assert.Equal(HttpMethod.Get, handler.Method);
      Assert.Equal(plan ? "Bearer synthetic-access-1" : $"Bearer {Token}", handler.Authorization);
      Assert.Equal(plan ? sessionId.ToString("D") : null, handler.SessionId);
      var request = await received.Task.WaitAsync(deadline.Token);
      Assert.Equal("response.create", request.GetProperty("type").GetString());
      Assert.False(request.GetProperty("store").GetBoolean());
      Assert.False(request.TryGetProperty("stream", out _));
      Assert.False(request.TryGetProperty("previous_response_id", out _));
    } finally {
      await manager.ShutdownAsync().WaitAsync(TestTimeout);
    }
  }

  [Fact]
  public async Task ConnectCancellationCancelsAnUnansweredUpgrade() {
    using var deadline = new CancellationTokenSource(TestTimeout);
    var reachedServer = Signal();
    await using var server = await LoopbackServer.StartAsync(async context => {
      reachedServer.TrySetResult();
      try {
        await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted);
      } catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) {
        // The client abandoned its handshake.
      }
    });
    var handler = new LoopbackHandshakeHandler(server.Address);
    using var connector = new ResponsesSocketConnector(handler);
    using var cancellation = new CancellationTokenSource();

    Task<WebSocket> connecting = connector.ConnectAsync(Token, null, cancellation.Token);
    await reachedServer.Task.WaitAsync(deadline.Token);
    await cancellation.CancelAsync();

    await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await connecting.WaitAsync(deadline.Token));
    Assert.Equal(Endpoint, handler.OriginalUri?.AbsoluteUri);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task RejectsHandshakeFailuresWithoutFollowingRedirects(bool redirect) {
    using var deadline = new CancellationTokenSource(TestTimeout);
    int targetRequests = 0;
    int handshakeRequests = 0;
    await using var server = await LoopbackServer.StartAsync(async context => {
      if (context.Request.Path == "/redirect-target") {
        Interlocked.Increment(ref targetRequests);
        return;
      }
      Interlocked.Increment(ref handshakeRequests);
      context.Response.StatusCode = redirect ? StatusCodes.Status302Found : StatusCodes.Status401Unauthorized;
      if (redirect)
        context.Response.Headers.Location = "/redirect-target";
      await context.Response.CompleteAsync();
    });
    var handler = new LoopbackHandshakeHandler(server.Address);
    using var connector = new ResponsesSocketConnector(handler);

    await Assert.ThrowsAnyAsync<WebSocketException>(() => connector.ConnectAsync(Token, null, deadline.Token));

    Assert.Equal(Endpoint, handler.OriginalUri?.AbsoluteUri);
    Assert.Equal(1, handshakeRequests);
    Assert.Equal(0, targetRequests);
  }

  private sealed class LoopbackHandshakeHandler(Uri loopbackAddress) : DelegatingHandler(new SocketsHttpHandler {
    AllowAutoRedirect = false,
    UseCookies = false,
    UseProxy = false
  }) {
    internal Uri? OriginalUri { get; private set; }
    internal HttpMethod? Method { get; private set; }
    internal string? Authorization { get; private set; }
    internal string? SessionId { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
      OriginalUri = request.RequestUri;
      Method = request.Method;
      Authorization = request.Headers.Authorization?.ToString();
      SessionId = request.Headers.TryGetValues("session-id", out IEnumerable<string>? values) ? string.Join(",", values) : null;

      Uri originalUri = request.RequestUri ?? throw new InvalidOperationException("The WebSocket handshake URI was missing.");
      request.RequestUri = new Uri(loopbackAddress, originalUri.PathAndQuery);
      request.Headers.Host = request.RequestUri.Authority;
      return base.SendAsync(request, cancellationToken);
    }
  }

  private sealed class LoopbackServer(WebApplication app, Uri address) : IAsyncDisposable {
    internal Uri Address { get; } = address;

    internal static async Task<LoopbackServer> StartAsync(RequestDelegate handle) {
      var builder = WebApplication.CreateBuilder();
      builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
      var app = builder.Build();
      app.UseWebSockets();
      app.Run(handle);
      await app.StartAsync();
      return new LoopbackServer(app, new Uri(app.Urls.Single()));
    }

    public ValueTask DisposeAsync() => app.DisposeAsync();
  }
}
