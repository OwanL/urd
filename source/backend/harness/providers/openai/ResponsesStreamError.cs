using System.Text.Json;
using OpenAI.Responses;

#pragma warning disable OPENAI001, SCME0001 // Read the nested provider error from the pinned SDK's patch API.

namespace Urd.Core.Providers;

internal static class ResponsesStreamError {
  private const int MaximumNestedErrorBytes = 16 * 1024;

  internal static ProviderOperationException Read(StreamingResponseErrorUpdate error, ProviderCredentials? credentials) {
    // Some Responses endpoints send an error object instead of the SDK's top-level fields.
    // Prefer the canonical form when present rather than combining two different errors.
    if (string.IsNullOrWhiteSpace(error.Code) && string.IsNullOrWhiteSpace(error.Message) &&
        string.IsNullOrWhiteSpace(error.Param) &&
        error.Patch.TryGetJson("$.error"u8, out ReadOnlyMemory<byte> nested) && nested.Length <= MaximumNestedErrorBytes) {
      using var json = JsonDocument.Parse(nested);
      var details = json.RootElement;
      return ProviderOperationException.FromProviderStreamError(ReadString(details, "code"), ReadString(details, "message"),
          ReadString(details, "param"), credentials);
    }
    return ProviderOperationException.FromProviderStreamError(error.Code, error.Message, error.Param, credentials);
  }

  private static string? ReadString(JsonElement details, string name) =>
      details.ValueKind == JsonValueKind.Object && details.TryGetProperty(name, out var value) &&
          value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

#pragma warning restore OPENAI001, SCME0001
