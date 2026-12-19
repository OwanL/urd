using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text.Json;

namespace Urd.Core.Providers;

// Owns a socket and its continuation for one sequential agent run.
internal sealed class ResponsesSocketRun(TimeProvider? timeProvider = null, ResponsesSocketFallback? fallback = null) : IDisposable {
  internal const string PropertyName = "urd.responses.socket-run";
  private static readonly TimeSpan handshakeTimeout = TimeSpan.FromSeconds(10);
  // Client reuse limits, not provider timeout guarantees.
  private static readonly TimeSpan idleReuseLimit = TimeSpan.FromSeconds(55);
  private static readonly TimeSpan connectionReuseLimit = TimeSpan.FromMinutes(55);
  private const int MaximumResponseIds = 1024;
  private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
  private readonly ResponsesContinuation continuation = new();
  private readonly HashSet<string> responseIds = new(StringComparer.Ordinal);
  private WebSocket? socket;
  private (Guid Session, Guid Connection, long Generation, long CredentialVersion)? scope;
  private long connectedAt;
  private long completedAt;
  private bool httpOnly;
  private bool completed;
  private bool turnOpen;
  private bool disposed;

  internal bool ReusedConnection { get; private set; }
  internal bool SendStarted { get; private set; }
  internal bool ResponseStarted { get; private set; }
  internal bool UsedContinuation { get; private set; }
  internal int RequestBytes { get; private set; }

  internal async Task<HttpClient?> OpenTurnAsync(ProviderState state, Guid sessionId,
      Func<string, Guid?, CancellationToken, Task<WebSocket>> connect, CancellationToken ct,
      Action<Exception>? handshakeFailed = null, Action<ProviderStreamTerminal>? observeTerminal = null,
      ResponsesStreamActivity? activity = null) {
    ObjectDisposedException.ThrowIf(disposed, this);
    if (turnOpen)
      throw new InvalidOperationException("A socket turn is already open.");
    ct.ThrowIfCancellationRequested();
    SendStarted = ResponseStarted = UsedContinuation = false;
    RequestBytes = 0;
    var nextScope = (sessionId, state.Connection.Id, state.Generation, state.CredentialVersion);
    if (scope != nextScope) {
      Reset();
      httpOnly = false;
      scope = nextScope;
    }
    if (httpOnly || !state.Connection.SupportsResponsesSocket || state.Credentials?.RequiresSignIn == true) {
      Reset();
      return null;
    }
    if (fallback?.TryConsume(state) == true) {
      // Keep this recovery run on HTTPS, including retries of explicit rejections.
      Reset();
      httpOnly = true;
      return null;
    }

    if (socket?.State != WebSocketState.Open || responseIds.Count >= MaximumResponseIds ||
        clock.GetElapsedTime(connectedAt) >= connectionReuseLimit ||
        (completed && clock.GetElapsedTime(completedAt) >= idleReuseLimit))
      Reset();
    ReusedConnection = socket is not null;
    if (socket is null) {
      bool plan = state.Connection.Route == ProviderRoute.ChatGpt;
      string? token = plan ? state.Credentials?.AccessToken : state.Credentials?.ApiKey;
      if (string.IsNullOrWhiteSpace(token)) {
        httpOnly = true;
        return null;
      }
      using var deadline = new CancellationTokenSource(handshakeTimeout, clock);
      using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
      Task<WebSocket>? connecting = null;
      bool obtained = false;
      try {
        connecting = connect(token, plan ? sessionId : null, timeout.Token);
        socket = await connecting.WaitAsync(timeout.Token).ConfigureAwait(false);
        obtained = true;
        ct.ThrowIfCancellationRequested();
        if (socket.State != WebSocketState.Open)
          throw new WebSocketException();
        connectedAt = clock.GetTimestamp();
      } catch (Exception failure) {
        Reset();
        if (connecting is not null && !obtained)
          _ = DisposeLateSocketAsync(connecting);
        ct.ThrowIfCancellationRequested();
        handshakeFailed?.Invoke(failure);
        httpOnly = true;
        return null;
      }
    }
    completed = false;
    turnOpen = true;
    return new HttpClient(new TurnHandler(this, observeTerminal, activity), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
  }

  internal void UseHttps() => httpOnly = true;

  internal void ScheduleHttpFallback(ProviderState state) => fallback?.Schedule(state);

  internal void EndTurn(bool accepted) {
    if (!turnOpen)
      return;
    turnOpen = false;
    if (!accepted || !completed || socket?.State != WebSocketState.Open)
      Reset();
  }

  // Rebuilt history cannot use the old continuation. Preserve any handshake-driven HTTP fallback.
  internal void RetireConnection() {
    if (turnOpen)
      throw new InvalidOperationException("Cannot retire a socket during an open turn.");
    Reset();
  }

  public void Dispose() {
    if (disposed)
      return;
    disposed = true;
    turnOpen = false;
    Reset();
  }

  private bool AcceptResponse(string id) {
    ResponseStarted = true;
    return responseIds.Add(id);
  }

  private void Reset() {
    socket?.Dispose();
    socket = null;
    completed = false;
    continuation.Reset();
    responseIds.Clear();
  }

  private static async Task DisposeLateSocketAsync(Task<WebSocket> connecting) {
    try {
      (await connecting.ConfigureAwait(false)).Dispose();
    } catch {
      // An abandoned handshake cannot be used by this run.
    }
  }

  private sealed class TurnHandler(ResponsesSocketRun run, Action<ProviderStreamTerminal>? observeTerminal,
      ResponsesStreamActivity? activity) : HttpMessageHandler {
    private const int MaximumPooledRequestBytes = 1024 * 1024;
    private int sent;

    private async ValueTask<ReadOnlyMemory<byte>> CreateFrameAsync(HttpContent content, CancellationToken cancellation) {
      // ReadAsStreamAsync buffers the full SDK request, even when only its suffix goes on the wire.
      if (content.Headers.ContentLength is not long length || length is <= 0 or > MaximumPooledRequestBytes) {
        Stream stream = await content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellation).ConfigureAwait(false);
        return run.continuation.CreateFrame(document.RootElement);
      }

      int size = (int)length;
      byte[] buffer = ArrayPool<byte>.Shared.Rent(size);
      try {
        using var body = new MemoryStream(buffer, 0, size, writable: true);
        body.SetLength(0);
        await content.CopyToAsync(body, cancellation).ConfigureAwait(false);
        if (body.Length != size)
          throw new InvalidDataException("Unexpected Responses request size.");
        // The frame owns its bytes. Dispose the borrowed JSON before clearing the full rental.
        using var document = JsonDocument.Parse(buffer.AsMemory(0, size));
        return run.continuation.CreateFrame(document.RootElement);
      } finally {
        ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
      }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
      if (Interlocked.Exchange(ref sent, 1) != 0 || !run.turnOpen) {
        run.Reset();
        throw new HttpRequestException("Responses WebSocket turn is unavailable.", new WebSocketException(WebSocketError.InvalidState));
      }
      try {
        if (request.Content is null)
          throw new InvalidOperationException();
        ReadOnlyMemory<byte> frame = await CreateFrameAsync(request.Content, cancellationToken).ConfigureAwait(false);
        run.UsedContinuation = run.continuation.UsedContinuation;
        run.RequestBytes = frame.Length;
        cancellationToken.ThrowIfCancellationRequested();
        if (run.socket?.State != WebSocketState.Open)
          throw new WebSocketException(WebSocketError.InvalidState);
        // From this point a send failure does not prove that the provider received nothing.
        run.SendStarted = true;
        try {
          await run.socket.SendAsync(frame, WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
        } catch (IOException failure) {
          throw new HttpRequestException(HttpRequestError.ConnectionError, "Responses WebSocket send failed.", failure);
        }
        var stream = new ResponsesSocketStream(run.socket, response => {
          run.continuation.Complete(response);
          run.completedAt = run.clock.GetTimestamp();
          run.completed = true;
        }, run.AcceptResponse, observeTerminal, activity);
        var content = new StreamContent(stream);
        content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request };
      } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
        run.Reset();
        throw;
      } catch (Exception failure) {
        run.Reset();
        throw new HttpRequestException("Responses WebSocket request failed.", failure);
      }
    }
  }
}
