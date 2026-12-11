using System.Net.WebSockets;
using System.Text;
using Urd.Backend.Tests.Support;

namespace Urd.Backend.Tests.Providers;

internal sealed class ScriptedWebSocket(params string[] messages) : WebSocket {
  private WebSocketState state = WebSocketState.Open;

  internal TaskCompletionSource Disposed { get; } = TestAsync.Signal();
  internal List<string> Frames { get; } = [];
  internal bool CloseAfterMessages { get; init; }
  internal bool RejectSend { get; init; }
  internal bool FailReceive { get; init; }
  internal Exception? FailureAfterSend { get; init; }
  internal int Receives { get; private set; }

  public override WebSocketCloseStatus? CloseStatus => CloseAfterMessages && Receives > messages.Length
      ? WebSocketCloseStatus.EndpointUnavailable : null;
  public override string? CloseStatusDescription => CloseStatus is null ? null : "fixture close reason";
  public override WebSocketState State => state;
  public override string? SubProtocol => null;

  internal void Close() => state = WebSocketState.Closed;

  public override void Abort() => Close();

  public override void Dispose() {
    Close();
    Disposed.TrySetResult();
  }

  public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
      throw new NotSupportedException();
  public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
      throw new NotSupportedException();

  public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage,
      CancellationToken cancellationToken) {
    if (RejectSend)
      throw new WebSocketException();
    Frames.Add(Encoding.UTF8.GetString(buffer.AsSpan()));
    return FailureAfterSend is null ? Task.CompletedTask : Task.FromException(FailureAfterSend);
  }

  public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) {
    cancellationToken.ThrowIfCancellationRequested();
    int index = Receives++;
    if (FailReceive)
      throw new WebSocketException();
    if (index >= messages.Length && CloseAfterMessages)
      return Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, true, CloseStatus, CloseStatusDescription));
    if (index >= messages.Length)
      throw new WebSocketException();
    byte[] bytes = Encoding.UTF8.GetBytes(messages[index]);
    bytes.CopyTo(buffer.AsSpan());
    return Task.FromResult(new WebSocketReceiveResult(bytes.Length, WebSocketMessageType.Text, true));
  }
}
