using System.Net.WebSockets;

namespace Urd.Core.Providers;

// Owned by ProviderManager. Each authenticated upgrade belongs to one execution, never to a pool of sessions.
internal sealed class ResponsesSocketConnector(HttpMessageHandler handler) : IDisposable {
  private static readonly Uri Endpoint = new("wss://api.openai.com/v1/responses");
  private readonly HttpMessageInvoker upgrades = new(handler);

  internal ResponsesSocketConnector() : this(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false }) { }

  internal async Task<WebSocket> ConnectAsync(string token, Guid? sessionId, CancellationToken ct) {
    var socket = new ClientWebSocket();
    try {
      socket.Options.SetRequestHeader("Authorization", $"Bearer {token}");
      if (sessionId is Guid id) socket.Options.SetRequestHeader("session-id", id.ToString("D"));
      // The service can buffer output without sending SSE-style heartbeats. Require a pong,
      // not generated text, to distinguish a dead connection from a slow model.
      socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(25);
      socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(20);
      await socket.ConnectAsync(Endpoint, upgrades, ct).ConfigureAwait(false);
      return socket;
    } catch {
      socket.Dispose();
      throw;
    }
  }

  public void Dispose() => upgrades.Dispose();
}
