using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Urd.Core.Providers;

// Adapts one Responses WebSocket turn to the SSE stream consumed by the native SDK.
// The completion callback borrows the parsed response only for the duration of the call.
internal sealed class ResponsesSocketStream(WebSocket socket, Action<JsonElement> completed, Func<string, bool>? acceptId = null,
    Action<ProviderStreamTerminal>? observeTerminal = null, ResponsesStreamActivity? activity = null) : Stream {
  // A completed response can contain the full native output plus response metadata.
  internal const int MaximumMessageBytes = LlmProviderContext.MaximumEnvelopeBytes;
  // Leave room for the SSE header and delimiter so compact events need no copy or reserialization.
  private const int HeaderSpace = 256;
  private const int TrailerSpace = 2;
  private const int MaximumBufferSize = HeaderSpace + MaximumMessageBytes + TrailerSpace;
  private byte[] message = new byte[8192];
  private ReadOnlyMemory<byte> pending;
  private string? responseId;
  private bool terminal;
  private bool failed;
  private ReceiveFailure? receiveFailure;
  private bool disposed;

  internal enum ReceiveFailure { PeerClosed, TransportRead, InvalidEvent }

  internal sealed class ReceiveException(ReceiveFailure failure, ProviderDiagnostic.Cause? transportCause = null,
      int? webSocketCloseStatus = null) : IOException(failure switch {
    ReceiveFailure.PeerClosed => "Responses WebSocket peer closed the connection.",
    ReceiveFailure.TransportRead => "Responses WebSocket transport read failed.",
    _ => "Invalid or unexpected Responses WebSocket stream event."
  }) {
    internal ReceiveFailure Failure { get; } = failure;
    internal ProviderDiagnostic.Cause? TransportCause { get; } = transportCause;
    internal int? WebSocketCloseStatus { get; } = webSocketCloseStatus;
  }

  public override bool CanRead => !disposed;
  public override bool CanSeek => false;
  public override bool CanWrite => false;
  public override long Length => throw new NotSupportedException();
  public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

  public override int Read(byte[] buffer, int offset, int count) =>
      ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

  public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
      ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

  public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) {
    ObjectDisposedException.ThrowIf(disposed, this);
    if (buffer.IsEmpty)
      return 0;
    if (failed)
      throw receiveFailure is { } failure ? new ReceiveException(failure) : new IOException("Invalid Responses WebSocket stream.");
    while (pending.IsEmpty) {
      if (terminal)
        return 0;
      await ReceiveMessage(cancellationToken).ConfigureAwait(false);
    }
    int count = Math.Min(buffer.Length, pending.Length);
    pending[..count].CopyTo(buffer);
    pending = pending[count..];
    return count;
  }

  private async Task ReceiveMessage(CancellationToken cancellationToken) {
    try {
      int end = HeaderSpace;
      ValueWebSocketReceiveResult result;
      do {
        // At the exact limit allow an empty final fragment, but reject any additional byte.
        if (end == message.Length - TrailerSpace && message.Length < MaximumBufferSize)
          Array.Resize(ref message, Math.Min(message.Length * 2, MaximumBufferSize));
        int available = Math.Max(1, message.Length - TrailerSpace - end);
        result = await ReceiveFrame(message.AsMemory(end, available), cancellationToken).ConfigureAwait(false);
        if (result.MessageType == WebSocketMessageType.Close)
          throw new ReceiveException(ReceiveFailure.PeerClosed,
              webSocketCloseStatus: socket.CloseStatus is { } closeStatus ? (int)closeStatus : null);
        if (result.Count > 0) activity?.RecordSocketBytes(result.Count);
        end += result.Count;
        if (result.MessageType != WebSocketMessageType.Text || end > HeaderSpace + MaximumMessageBytes)
          throw new IOException();
      } while (!result.EndOfMessage);

      var json = message.AsMemory(HeaderSpace, end - HeaderSpace);
      using var document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
      JsonElement root = document.RootElement;
      // We send only on the implicit default stream. Even an error on a named stream isn't ours.
      if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("stream_id", out _) ||
          !root.TryGetProperty("type", out JsonElement typeValue) || typeValue.ValueKind != JsonValueKind.String)
        throw new IOException();
      string? type = typeValue.GetString();
      if (string.IsNullOrEmpty(type) || Encoding.UTF8.GetByteCount(type) > HeaderSpace - "event: \ndata: "u8.Length ||
          type.Any(character => char.IsControl(character) || char.IsWhiteSpace(character)))
        throw new IOException();
      if (observeTerminal is not null) {
        try {
          var observation = ResponsesTerminalObservation.Read(root, responseId, type);
          if (observation is not null)
            observeTerminal(observation);
        } catch (Exception) {
          // Diagnostics must not change the stream's behavior.
        }
      }
      bool hasResponse = root.TryGetProperty("response", out JsonElement response);
      if (hasResponse && (response.ValueKind != JsonValueKind.Object || type == "error"))
        throw new IOException();
      string? eventId = ReadId(root, "response_id");
      string? objectId = hasResponse ? ReadId(response, "id") : null;
      // The plan endpoint can announce socket metadata before assigning a response ID.
      if (responseId is null && type == "codex.response.metadata" && !hasResponse && eventId is null) {
        activity?.RecordSocketEvent(type);
        return;
      }
      if (responseId is null) {
        if (type != "error") {
          if (type != "response.created" || objectId is null || (acceptId is not null && !acceptId(objectId)))
            throw new IOException();
          responseId = objectId;
        }
      } else if (type == "response.created") {
        throw new IOException();
      }
      if ((eventId is not null && eventId != responseId) || (objectId is not null && objectId != responseId))
        throw new IOException();
      if (type is "response.completed" or "response.incomplete" or "response.failed") {
        if (responseId is null || objectId != responseId)
          throw new IOException();
        if (type == "response.completed")
          completed(response);
      }
      terminal = type is "response.completed" or "response.incomplete" or "response.failed" or "error";
      activity?.RecordSocketEvent(type);
      // Literal CR/LF bytes in valid JSON are whitespace, never string content. Keep a
      // pretty-printed event on a single data line without changing escaped newlines.
      if (json.Span.ContainsAny((byte)'\r', (byte)'\n')) {
        json.Span.Replace((byte)'\r', (byte)' ');
        json.Span.Replace((byte)'\n', (byte)' ');
      }
      int start = HeaderSpace - "event: \ndata: "u8.Length - Encoding.UTF8.GetByteCount(type);
      "event: "u8.CopyTo(message.AsSpan(start));
      Encoding.UTF8.GetBytes(type, message.AsSpan(start + "event: "u8.Length));
      "\ndata: "u8.CopyTo(message.AsSpan(HeaderSpace - "\ndata: "u8.Length));
      "\n\n"u8.CopyTo(message.AsSpan(end));
      pending = message.AsMemory(start, end + TrailerSpace - start);
    } catch (OperationCanceledException) {
      failed = true;
      throw;
    } catch (ReceiveException error) {
      failed = true;
      receiveFailure = error.Failure;
      throw;
    } catch (Exception error) when (error is WebSocketException or JsonException or IOException or InvalidOperationException or ArgumentException) {
      failed = true;
      // Provider payloads and close descriptions must not escape through exceptions.
      receiveFailure = ReceiveFailure.InvalidEvent;
      throw new ReceiveException(receiveFailure.Value, ProviderDiagnostic.Describe(error, null));
    }
  }

  private async ValueTask<ValueWebSocketReceiveResult> ReceiveFrame(Memory<byte> buffer, CancellationToken cancellationToken) {
    try {
      return await socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
    } catch (Exception error) when (error is WebSocketException or SocketException or IOException or InvalidOperationException or ArgumentException) {
      throw new ReceiveException(ReceiveFailure.TransportRead, ProviderDiagnostic.Describe(error, null));
    }
  }

  private static string? ReadId(JsonElement element, string property) {
    if (!element.TryGetProperty(property, out JsonElement value))
      return null;
    if (value.ValueKind != JsonValueKind.String)
      throw new IOException();
    string? id = value.GetString();
    if (string.IsNullOrWhiteSpace(id) || id.Length > 1024)
      throw new IOException();
    return id;
  }

  protected override void Dispose(bool disposing) {
    disposed = true;
    base.Dispose(disposing);
  }

  public override void Flush() { }
  public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
  public override void SetLength(long value) => throw new NotSupportedException();
  public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
