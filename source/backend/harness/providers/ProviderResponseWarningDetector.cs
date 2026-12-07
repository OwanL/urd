using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Urd.Core.Providers;

// A warning records only the first discarded shape, not provider-controlled names or values.
internal sealed class ProviderResponseWarningDetector(LlmApi api) {
  private const int maximumFields = 32;
  private ProviderResponseWarningLocation? first;

  internal bool HasWarning => first is not null;

  internal void Inspect(JsonElement element, ProviderResponseWarningLocation location, ReadOnlySpan<string> handledFields) {
    if (HasWarning || element.ValueKind != JsonValueKind.Object) return;
    int inspected = 0;
    foreach (JsonProperty property in element.EnumerateObject()) {
      if (++inspected > maximumFields) break;
      if (IsNonEmpty(property.Value) && !IsHandled(property, handledFields)) {
        Flag(location);
        break;
      }
    }
  }

  internal void Flag(ProviderResponseWarningLocation location) => first ??= location;

  internal void Attach(ChatResponseUpdate update) {
    if (first is { } location)
      (update.AdditionalProperties ??= [])[ProviderResponseWarning.PropertyName] = new ProviderResponseWarning(api, location);
  }

  private static bool IsHandled(JsonProperty property, ReadOnlySpan<string> fields) {
    foreach (string field in fields) {
      if (property.NameEquals(field)) return true;
    }
    return false;
  }

  private static bool IsNonEmpty(JsonElement value) => value.ValueKind switch {
    JsonValueKind.Null or JsonValueKind.Undefined => false,
    JsonValueKind.String => !value.ValueEquals(""u8),
    JsonValueKind.Array => value.GetArrayLength() != 0,
    JsonValueKind.Object => value.EnumerateObject().MoveNext(),
    _ => true
  };
}
