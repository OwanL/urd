using System.Text.Json;
using OpenAI.Responses;

#pragma warning disable OPENAI001, SCME0001 // Read the nested provider error from the pinned SDK's patch API.

namespace Urd.Core.Providers;

// Raw fields are scoped to the rejected exchange, never the exception or diagnostic.
internal sealed class ResponsesStreamError(string? code, string? message, string? param, string? responseId,
    ProviderCredentials? credentials) {
  private const int MaximumNestedErrorBytes = 16 * 1024;

  private string? Code { get; } = code;
  private string? Param { get; } = param;
  private string? ResponseId { get; } = responseId;
  internal ProviderOperationException Exception { get; } =
      ProviderOperationException.FromProviderStreamError(code, message, param, credentials);
  internal ProviderStreamTerminalErrorCode DiagnosticCode => ResponsesTerminalObservation.ClassifyCode(Code);

  internal bool MatchesResponse(string? id) => id is null || ResponseId is null || ResponseId == id;

  // An error event and its failed envelope may use different wording. Compare the actual
  // code (not a lossy diagnostic category) and reject changes to the affected field or outcome.
  internal bool Matches(ResponsesStreamError other, string? createdId) => !string.IsNullOrWhiteSpace(Code) &&
      Code == other.Code && Param == other.Param && Exception.Failure == other.Exception.Failure &&
      other.MatchesResponse(createdId ?? ResponseId);

  internal static ResponsesStreamError Read(StreamingResponseFailedUpdate failed, ProviderCredentials? credentials) =>
      new(failed.Response?.Error?.Code.ToString(), failed.Response?.Error?.Message, failed.Response?.Error?.Param,
          failed.Response?.Id, credentials);

  internal static ResponsesStreamError Read(StreamingResponseErrorUpdate error, ProviderCredentials? credentials) {
    error.Patch.TryGetValue("$.response_id"u8, out string? responseId);
    // Some Responses endpoints send an error object instead of the SDK's top-level fields.
    // Prefer the canonical form when present rather than combining two different errors.
    if (string.IsNullOrWhiteSpace(error.Code) && string.IsNullOrWhiteSpace(error.Message) &&
        string.IsNullOrWhiteSpace(error.Param) &&
        error.Patch.TryGetJson("$.error"u8, out ReadOnlyMemory<byte> nested) && nested.Length <= MaximumNestedErrorBytes) {
      using var json = JsonDocument.Parse(nested);
      var details = json.RootElement;
      return new(ReadString(details, "code"), ReadString(details, "message"),
          ReadString(details, "param"), responseId, credentials);
    }
    return new(error.Code, error.Message, error.Param, responseId, credentials);
  }

  private static string? ReadString(JsonElement details, string name) =>
      details.ValueKind == JsonValueKind.Object && details.TryGetProperty(name, out var value) &&
          value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

#pragma warning restore OPENAI001, SCME0001
