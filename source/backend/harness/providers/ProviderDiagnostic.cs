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
