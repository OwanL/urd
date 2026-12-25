using System.Globalization;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json.Serialization;

namespace Urd.Core.Providers;

internal enum ProviderArgumentRejection { MissingArguments, InvalidArgumentsJson, ArgumentsNotObject }
internal sealed record ProviderStreamFailure(ProviderStreamTerminalErrorCode Code, ProviderFailureKind Classification,
    string? FollowingUpdate);

// Safe to persist: no exception messages, URLs, credentials or request content.
public sealed record ProviderDiagnostic(ProviderRoute Route, Guid ConnectionId, Guid? SessionId, string Transport,
    string Stage, ProviderFailure? Failure, int? HttpStatus, string? ExceptionType, string? HttpRequestError,
    string? SocketError, string? WebSocketError, string? WebSocketReceiveFailure) {
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public ProviderStreamActivity? StreamActivity { get; init; }
  public ProviderStreamTerminal? WireTerminal { get; init; }
  public ProviderStreamTerminalKind? SdkTerminal { get; init; }
  [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  internal ProviderStreamFailure? StreamFailure { get; init; }
  public int? WebSocketCloseStatus { get; init; }
  public bool? WebSocketReused { get; init; }
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public bool? WebSocketContinuation { get; init; }
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public int? WebSocketFrameBytes { get; init; }
  public CompletedOutputLimit? CompletedOutputLimit { get; init; }
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public int? OpaqueReasoningItems { get; init; }
  [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  internal ProviderArgumentRejection? ArgumentRejection { get; init; }
  public Guid? RecoveryId { get; init; }
  public ProviderRecovery? Recovery { get; init; }

  // Display only classified facts, never a close description or raw provider message.
  internal string RetryReason() => this switch {
    { WebSocketCloseStatus: 1012 } => "WebSocket closed: service restart (1012)",
    { WebSocketCloseStatus: { } code } => string.Create(CultureInfo.InvariantCulture, $"WebSocket closed (code {code})"),
    { WebSocketReceiveFailure: "PeerClosed" } => "WebSocket closed",
    { WebSocketReceiveFailure: "TransportRead" } => "WebSocket read failed",
    { StreamFailure.Code: ProviderStreamTerminalErrorCode.ServerError } => "Server error",
    { StreamFailure.Code: ProviderStreamTerminalErrorCode.OverloadedError } => "Server overloaded",
    { StreamFailure.Code: ProviderStreamTerminalErrorCode.ApiError } => "API error",
    { Failure: ProviderFailure.RateLimited } => "Rate limited",
    { StreamFailure.Code: ProviderStreamTerminalErrorCode.PreviousResponseNotFound } => "Previous response not found",
    { StreamFailure.Code: ProviderStreamTerminalErrorCode.WebSocketConnectionLimitReached } => "WebSocket connection limit reached",
    { HttpStatus: >= 400 } => string.Create(CultureInfo.InvariantCulture, $"HTTP {HttpStatus}"),
    { Stage: "response-headers-timeout" } => "Timed out waiting for response headers",
    { Stage: "first-stream-event-timeout" } => "Timed out waiting for the first response event",
    { Stage: "stream-timeout" } => "Stream timed out",
    { Stage: "stream-transport-timeout" } => "No response data for 45 seconds",
    { Stage: "stream-idle-timeout" } => "No model progress for 10 minutes",
    { Failure: ProviderFailure.IncompleteResponse } => "Stream ended before completion",
    { Transport: "websocket" } => "WebSocket connection lost",
    _ => "HTTPS connection lost"
  };

  internal sealed record Cause(int? HttpStatus, string? ExceptionType, string? HttpRequestError,
      string? SocketError, string? WebSocketError, string? WebSocketReceiveFailure, int? WebSocketCloseStatus);

  internal static Cause Describe(Exception error, int? status) {
    string? httpRequestError = null, socketError = null, webSocketError = null, webSocketReceiveFailure = null;
    int? webSocketCloseStatus = null;
    string? exceptionType = null;
    for (Exception? cause = error; cause is not null; cause = cause.InnerException) {
      exceptionType = cause.GetType().Name;
      var requestError = cause switch {
        HttpRequestException http => http.HttpRequestError,
        HttpIOException http => http.HttpRequestError,
        _ => System.Net.Http.HttpRequestError.Unknown
      };
      if (requestError != System.Net.Http.HttpRequestError.Unknown)
        httpRequestError = requestError.ToString();
      if (status is null && cause is HttpRequestException { StatusCode: { } httpStatus } && (int)httpStatus is >= 100 and <= 599)
        status = (int)httpStatus;
      switch (cause) {
        case SocketException socket:
          socketError = socket.SocketErrorCode.ToString();
          break;
        case WebSocketException socket:
          webSocketError = socket.WebSocketErrorCode.ToString();
          break;
        case ResponsesSocketStream.ReceiveException receive:
          webSocketReceiveFailure = receive.Failure.ToString();
          exceptionType = receive.TransportCause?.ExceptionType ?? exceptionType;
          httpRequestError = receive.TransportCause?.HttpRequestError ?? httpRequestError;
          socketError = receive.TransportCause?.SocketError ?? socketError;
          webSocketError = receive.TransportCause?.WebSocketError ?? webSocketError;
          webSocketCloseStatus = receive.WebSocketCloseStatus ?? receive.TransportCause?.WebSocketCloseStatus ?? webSocketCloseStatus;
          break;
      }
    }
    return new(status, exceptionType, httpRequestError, socketError, webSocketError, webSocketReceiveFailure,
        webSocketCloseStatus);
  }
}

// Counts and monotonic timings only. Update names come from SDK types, never wire strings.
public sealed record ProviderStreamActivity(Guid? UsageId, long ElapsedMs, long? HeadersMs, long? FirstUpdateMs,
    long BodyReads, long BodyBytes, long CommentLines, long? LastByteAgoMs,
    long SdkUpdates, string? LastUpdate, long ModelUpdates, string? LastModelUpdate, long ModelIdleMs) {
  public long StatusEvents { get; init; }
  public long OutputEvents { get; init; }
  public long TerminalEvents { get; init; }
  public long OtherEvents { get; init; }
}

public enum ProviderRecovery {
  RetryingOnHttps,
  SkippedAfterSend,
  HttpsRetrySucceeded,
  HttpsRetryFailed,
  HttpsRetryCancelled
}

public sealed record CompletedOutputLimit(string Stage, string ItemKind, int ItemIndex, int ItemBytes,
    long CumulativeBytes, int LimitBytes);
