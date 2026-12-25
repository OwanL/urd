using System.ClientModel;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Urd.Core.Providers;

// Provider error text is retained only after known credentials are redacted and output is bounded.
public sealed class ProviderOperationException : Exception {
  private const int MaximumErrorBodyBytes = 16 * 1024;
  private const int MaximumMessageLength = 1024;
  private static readonly string[] httpDateFormats = ["r", "dddd, dd-MMM-yy HH:mm:ss 'GMT'", "ddd MMM d HH:mm:ss yyyy"];

  public ProviderOperationException(ProviderFailure failure) : this(failure, failure.ToString(), null) { }

  internal ProviderOperationException(ProviderFailure failure, string reason) :
      this(failure, $"{failure}: {reason}", reason) { }

  private ProviderOperationException(ProviderFailure failure, string message, string? reason, Exception? inner = null)
      : base(message, inner) {
    Failure = failure;
    Reason = reason;
  }

  public ProviderFailure Failure { get; }
  public string? Reason { get; }
  internal ProviderArgumentRejection? ArgumentRejection { get; set; }
  internal Guid? OutputRecoveryId { get; private init; }
  internal int? OpaqueReasoningItems {
    get;
    init {
      field = value;
      if (value is not null) OutputRecoveryId = NewRecoveryId();
    }
  }
  internal CompletedOutputLimit? OutputLimit {
    get;
    init {
      field = value;
      if (value is not null) OutputRecoveryId = NewRecoveryId();
    }
  }
  internal bool HitOutputLimit => OutputLimit is not null || OpaqueReasoningItems is not null;

  private static Guid? NewRecoveryId() {
    try {
      return Guid.NewGuid();
    } catch (Exception) {
      return null; // A missing diagnostic link must not replace the provider error.
    }
  }

  internal ProviderFailureKind FailureKind { get; private init; }
  internal TimeSpan? RetryAfter { get; private init; }
  internal bool IsRetryableRateLimit { get; private init; }
  internal bool IsPreStreamServiceUnavailable { get; private init; }
  internal bool ModelUnavailableBeforeOutput { get; private init; }
  internal bool IsSocketConnectionLost { get; private init; }
  internal bool IsReadTimeout { get; private init; }
  internal bool IsInvalidSocketEvent { get; private init; }
  internal ProviderDiagnostic.Cause? DiagnosticCause { get; private init; }

  internal static ProviderOperationException FromProviderError(Exception error,
      bool discovery = false, bool contextWindow = false, ProviderCredentials? credentials = null,
      bool socketTransport = false, int? preStreamHttpStatus = null, TimeProvider? clock = null) {
    ProviderErrorDetails? details = error is ClientResultException clientError ? ReadErrorDetails(clientError) : null;
    ProviderFailure failure = error switch {
      ClientResultException { Status: 401 } => ProviderFailure.AuthenticationRequired,
      ClientResultException { Status: 403 } => ProviderFailure.PlanAccessDenied,
      ClientResultException { Status: 429 } when !IsQuotaError(details?.Code) && !IsQuotaError(details?.Type) =>
          ProviderFailure.RateLimited,
      HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } when !socketTransport => ProviderFailure.RateLimited,
      ClientResultException when contextWindow && IsContextWindowExceededCode(details?.Code) =>
          ProviderFailure.ContextWindowExceeded,
      ClientResultException { Status: 400 or 422 } when IsModelImageRejection(details?.Code, details?.Message) =>
          ProviderFailure.ImageInputUnsupported,
      ClientResultException { Status: 404 or 405 or 501 } when discovery => ProviderFailure.DiscoveryUnsupported,
      ClientResultException or HttpRequestException or IOException or OperationCanceledException => ProviderFailure.ProviderUnavailable,
      _ => ProviderFailure.InvalidProviderResponse
    };

    int? status = details?.Status is >= 100 and <= 599 ? details.Status : null;
    var cause = ProviderDiagnostic.Describe(error, status);
    if (cause.WebSocketReceiveFailure == "InvalidEvent")
      return new(ProviderFailure.ProviderUnavailable, "Invalid or unexpected Responses WebSocket stream event.") {
        DiagnosticCause = cause,
        IsInvalidSocketEvent = true
      };
    if (socketTransport && cause.HttpStatus is null &&
        (cause.HttpRequestError == nameof(HttpRequestError.ConnectionError) || cause.SocketError is not null || cause.WebSocketError is not null ||
         cause.WebSocketReceiveFailure is "PeerClosed" or "TransportRead")) {
      string detail = cause.WebSocketReceiveFailure switch {
        "PeerClosed" when cause.WebSocketCloseStatus is { } code =>
            string.Create(CultureInfo.InvariantCulture, $"The provider closed the WebSocket (code {code})."),
        "PeerClosed" => "The provider closed the WebSocket.",
        _ => "The Responses connection was lost."
      };
      return new(ProviderFailure.ProviderUnavailable, $"{detail} The request may have been processed.") {
        DiagnosticCause = cause,
        IsSocketConnectionLost = true,
        FailureKind = ProviderFailureKind.Transient
      };
    }

    if (details is not null && status is null)
      return new(failure, "No HTTP response received from the provider.") { DiagnosticCause = cause, FailureKind = ProviderFailureKind.Transient };

    if (details is not null) {
      bool rejectedBeforeStream = !socketTransport && status == preStreamHttpStatus;
      bool serviceUnavailable = rejectedBeforeStream && status == (int)HttpStatusCode.ServiceUnavailable;
      return new(failure, FormatMessage(failure, details.Message, details.Code, details.Param, details.RequestId,
          status, null, credentials), null) {
        DiagnosticCause = cause,
        FailureKind = ClassifyStatus(status, details.Type, details.Code),
        IsRetryableRateLimit = rejectedBeforeStream && failure == ProviderFailure.RateLimited,
        IsPreStreamServiceUnavailable = serviceUnavailable,
        ModelUnavailableBeforeOutput = rejectedBeforeStream && status is 401 or 403,
        RetryAfter = ClassifyStatus(status, details.Type, details.Code) == ProviderFailureKind.Transient
            ? ReadRetryAfter(((ClientResultException)error).GetRawResponse()?.Headers, clock) : null
      };
    }

    if (error is ResponsesSocketStream.ReceiveException receiveError)
      return new(failure, receiveError.Message) {
        DiagnosticCause = cause,
        FailureKind = receiveError.Failure == ResponsesSocketStream.ReceiveFailure.InvalidEvent
            ? ProviderFailureKind.Permanent : ProviderFailureKind.Transient
      };

    return new(failure, FormatMessage(failure, null, null, null, null, null, error.GetType().Name, credentials), null) {
      DiagnosticCause = cause,
      FailureKind = error switch {
        HttpRequestException { StatusCode: { } httpStatus } => ClassifyStatus((int)httpStatus, null, null),
        HttpRequestException or IOException or OperationCanceledException or System.Net.Sockets.SocketException or
            System.Net.WebSockets.WebSocketException => ProviderFailureKind.Transient,
        _ => ProviderFailureKind.Permanent
      }
    };
  }

  internal static ProviderOperationException FromHttpError(int status, string? type, string? code, string? message,
      string? requestId, TimeSpan? retryAfter, ProviderCredentials? credentials) {
    ProviderFailure failure = status switch {
      401 => ProviderFailure.AuthenticationRequired,
      403 => ProviderFailure.PlanAccessDenied,
      429 when !IsQuotaError(type) && !IsQuotaError(code) => ProviderFailure.RateLimited,
      400 or 413 or 422 when IsContextWindowExceededCode(code ?? type) ||
          message?.StartsWith("prompt is too long:", StringComparison.OrdinalIgnoreCase) == true => ProviderFailure.ContextWindowExceeded,
      400 or 422 when IsModelImageRejection(code, message) => ProviderFailure.ImageInputUnsupported,
      _ => ProviderFailure.ProviderUnavailable
    };
    bool serviceUnavailable = status == (int)HttpStatusCode.ServiceUnavailable;
    return new(failure, FormatMessage(failure, message, code ?? type, null, requestId, status, null, credentials), null) {
      DiagnosticCause = ProviderDiagnostic.Describe(new HttpRequestException(), status),
      FailureKind = ClassifyStatus(status, type, code),
      IsRetryableRateLimit = failure == ProviderFailure.RateLimited,
      IsPreStreamServiceUnavailable = serviceUnavailable,
      ModelUnavailableBeforeOutput = status is 401 or 403,
      RetryAfter = ClassifyStatus(status, type, code) == ProviderFailureKind.Transient ? retryAfter : null
    };
  }

  internal static ProviderOperationException FromCleanupFailure(ProviderOperationException failure) =>
      new(failure.Failure, failure.Message, failure.Reason, failure) { DiagnosticCause = failure.DiagnosticCause };

  internal static ProviderOperationException FromModelAdmissionFailure(ProviderOperationException failure) =>
      new(failure.Failure, failure.Message, failure.Reason, failure) { ModelUnavailableBeforeOutput = true };

  internal static ProviderOperationException FromProviderStreamError(string? code, string? message,
      string? param, ProviderCredentials? credentials) {
    ProviderFailure failure = ProviderFailure.ProviderUnavailable;
    if (IsContextWindowExceededCode(code))
      failure = ProviderFailure.ContextWindowExceeded;
    else if (IsModelImageRejection(code, message))
      failure = ProviderFailure.ImageInputUnsupported;
    else if (code == "rate_limit_exceeded")
      failure = ProviderFailure.RateLimited;
    return new(failure, FormatMessage(failure, message, code, param, null, null, null, credentials), null) {
      FailureKind = IsQuotaError(code) ? ProviderFailureKind.Quota : code switch {
        "rate_limit_exceeded" or "server_error" or "overloaded_error" or "api_error" => ProviderFailureKind.Transient,
        _ => ProviderFailureKind.Permanent
      }
    };
  }

  internal ProviderOperationException UncertainOutcome() => new(Failure,
      IsSocketConnectionLost ? Message : $"{Message} The request may have been processed.", Reason) {
    DiagnosticCause = DiagnosticCause,
    IsSocketConnectionLost = IsSocketConnectionLost,
    IsInvalidSocketEvent = IsInvalidSocketEvent,
    FailureKind = ProviderFailureKind.Uncertain
  };

  internal ProviderOperationException AfterHttpsRetry(ProviderDiagnostic initial) => new(Failure,
      BoundAndRedact($"{initial.RetryReason()}. HTTPS retry failed: {Message}", null), Reason) {
    DiagnosticCause = DiagnosticCause,
    FailureKind = FailureKind
  };

  internal static ProviderOperationException SocketRejected() =>
      new(ProviderFailure.ProviderUnavailable, "The provider rejected WebSocket continuation.") {
        FailureKind = ProviderFailureKind.SocketRejected
      };

  internal static ProviderOperationException StreamInterrupted() =>
      new(ProviderFailure.IncompleteResponse, "The provider stream ended before completion.") {
        FailureKind = ProviderFailureKind.Transient
      };

  internal static ProviderOperationException TransportStalled() =>
      new(ProviderFailure.ProviderUnavailable, "Timed out waiting for data on the ChatGPT response stream.") {
        FailureKind = ProviderFailureKind.TransportStalled
      };

  internal static ProviderOperationException StreamStalled(string reason) =>
      new(ProviderFailure.ProviderUnavailable, reason) { FailureKind = ProviderFailureKind.Stalled };

  internal static ProviderOperationException Timeout(string reason, bool cleanupFailed = false) =>
      new(ProviderFailure.ProviderUnavailable, reason) {
        IsReadTimeout = true,
        FailureKind = cleanupFailed ? ProviderFailureKind.Permanent : ProviderFailureKind.Transient
      };

  private static ProviderFailureKind ClassifyStatus(int? status, string? type, string? code) {
    if (IsQuotaError(type) || IsQuotaError(code)) return ProviderFailureKind.Quota;
    return status is 408 or 429 or >= 500 and <= 599 ? ProviderFailureKind.Transient : ProviderFailureKind.Permanent;
  }

  private static bool IsQuotaError(string? code) => code is
      "insufficient_quota" or "quota_exceeded" or "billing_hard_limit_reached" or "billing_not_active" or "usage_limit_reached";

  private static TimeSpan? ReadRetryAfter(System.ClientModel.Primitives.PipelineResponseHeaders? headers, TimeProvider? clock) {
    if (headers is null || !headers.TryGetValue("retry-after", out string? header) || header is null) return null;
    string value = header.Trim();
    if (long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long seconds))
      return seconds < TimeSpan.MaxValue.TotalSeconds ? TimeSpan.FromSeconds(seconds) : TimeSpan.MaxValue;
    if (value.Length > 0 && value.All(char.IsAsciiDigit))
      return TimeSpan.MaxValue;
    if (!DateTimeOffset.TryParseExact(value, httpDateFormats, CultureInfo.InvariantCulture,
        DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces, out var date))
      return null;
    TimeSpan delay = date - (clock ?? TimeProvider.System).GetUtcNow();
    return delay > TimeSpan.Zero ? delay : TimeSpan.Zero;
  }

  // Do not treat malformed images, unsupported formats or generic invalid requests as model capability evidence.
  private static bool IsModelImageRejection(string? code, string? message) {
    if (code is "model_does_not_support_image_input" or "model_does_not_support_images")
      return true;
    if (code is not (null or "invalid_value" or "invalid_request_error" or "invalid_request" or "unsupported_value"))
      return false;

    return message?.Trim().TrimEnd('.') is { } text && (text.Equals("This model does not support image inputs", StringComparison.OrdinalIgnoreCase)
        || text.Equals("This model does not support image input", StringComparison.OrdinalIgnoreCase)
        || text.Equals("This model does not support images", StringComparison.OrdinalIgnoreCase)
        || text.Equals("Invalid content type. image_url is only supported by certain models", StringComparison.OrdinalIgnoreCase));
  }

  internal static bool IsContextWindowExceededCode(string? code) => code == "context_length_exceeded";

  private static string FormatMessage(ProviderFailure failure, string? message, string? code, string? param,
      string? requestId, int? status, string? exceptionType, ProviderCredentials? credentials) {
    var text = new StringBuilder(failure.ToString());
    if (status is { } httpStatus) text.Append(" (HTTP ").Append(httpStatus).Append(')');
    if (exceptionType is not null) text.Append(" (").Append(exceptionType).Append(')');
    bool hasDetails = !string.IsNullOrWhiteSpace(message);
    if (hasDetails) text.Append(": ").Append(message);
    AppendDetail(text, "code", code, ref hasDetails);
    AppendDetail(text, "param", param, ref hasDetails);
    AppendDetail(text, "request ID", requestId, ref hasDetails);
    return BoundAndRedact(text.ToString(), credentials);
  }

  private static void AppendDetail(StringBuilder text, string label, string? value, ref bool hasDetails) {
    if (string.IsNullOrWhiteSpace(value)) return;
    text.Append(hasDetails ? "; " : ": ").Append(label).Append('=').Append(value);
    hasDetails = true;
  }

  private static string BoundAndRedact(string value, ProviderCredentials? credentials) {
    if (credentials is not null) {
      string[] secrets = new[] { credentials.ApiKey, credentials.AccessToken, credentials.RefreshToken,
          credentials.IdToken, credentials.Nonce }.OfType<string>().Where(secret => secret.Length > 0)
          .Distinct(StringComparer.Ordinal).OrderByDescending(secret => secret.Length).ToArray();
      foreach (string secret in secrets)
        value = value.Replace(secret, "[redacted]", StringComparison.Ordinal);
    }

    var normalized = new StringBuilder(value.Length);
    bool pendingSpace = false;
    foreach (char character in value) {
      if (char.IsControl(character) || char.IsWhiteSpace(character)) {
        pendingSpace = normalized.Length > 0;
        continue;
      }
      if (pendingSpace) normalized.Append(' ');
      normalized.Append(character);
      pendingSpace = false;
    }

    if (normalized.Length <= MaximumMessageLength) return normalized.ToString();
    int length = MaximumMessageLength - 3;
    if (char.IsHighSurrogate(normalized[length - 1])) length--;
    return normalized.ToString(0, length) + "...";
  }

  private static ProviderErrorDetails ReadErrorDetails(ClientResultException error) {
    int status = error.Status;
    var response = error.GetRawResponse();
    if (response is null) return new(status, null, null, null, null, null);

    string? requestId = response.Headers.TryGetValue("x-request-id", out var headerRequestId)
        ? headerRequestId : null;
    try {
      ReadOnlyMemory<byte> content = response.Content.ToMemory();
      if (content.Length > MaximumErrorBodyBytes) return new(status, null, null, null, requestId, null);
      using JsonDocument document = JsonDocument.Parse(content);
      JsonElement root = document.RootElement;
      if (root.ValueKind != JsonValueKind.Object) return new(status, null, null, null, requestId, null);

      JsonElement nested = root.TryGetProperty("error", out JsonElement providerError) &&
          providerError.ValueKind == JsonValueKind.Object ? providerError : default;
      string? message = FirstNonBlank(ReadString(nested, "message"), ReadString(root, "detail"), ReadString(root, "message"));
      string? code = FirstNonBlank(ReadString(nested, "code"), ReadString(root, "code"));
      string? param = FirstNonBlank(ReadString(nested, "param"), ReadString(root, "param"));
      requestId ??= ReadString(nested, "request_id") ?? ReadString(root, "request_id");
      string? type = FirstNonBlank(ReadString(nested, "type"), ReadString(root, "type"));
      return new(status, message, code, param, requestId, type);
    } catch (Exception parseError) when (parseError is JsonException or InvalidOperationException or ArgumentException) {
      return new(status, null, null, null, requestId, null);
    }
  }

  private static string? ReadString(JsonElement element, string property) =>
      element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out JsonElement value) &&
      value.ValueKind == JsonValueKind.String ? value.GetString() : null;

  private static string? FirstNonBlank(params string?[] values) =>
      values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

  private sealed record ProviderErrorDetails(int Status, string? Message, string? Code, string? Param, string? RequestId, string? Type);
}

public enum ProviderFailure {
  ConnectionChanged,
  AuthenticationRequired,
  PlanAccessDenied,
  SignInRejected,
  InvalidProviderResponse,
  ProviderUnavailable,
  RefreshUncertain,
  IncompleteResponse,
  Disconnecting,
  DiscoveryUnsupported,
  ContextWindowExceeded,
  ImageInputUnsupported,
  RateLimited,
  CopilotNotConfigured,
  CatalogRefreshInProgress,
  CredentialsUnavailable
}

internal enum ProviderFailureKind { Permanent, Transient, Quota, Stalled, TransportStalled, Uncertain, SocketRejected }
