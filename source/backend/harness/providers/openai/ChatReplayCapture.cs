using System.Runtime.InteropServices;
using System.Text.Json;
using OpenAI.Chat;
using Urd.Core.Execution;

#pragma warning disable SCME0001 // Only set explicitly supported properties on the native SDK message.

namespace Urd.Core.Providers;

// One exchange on an exact, keyed endpoint. Never splice opaque strings or forward arbitrary delta fields.
internal sealed class ChatReplayCapture(ProviderConnection connection, ProviderResponseWarningDetector warnings) {
  private const int MaximumBytes = 64 * 1024;
  private readonly List<JsonElement> details = [];
  private readonly Dictionary<int, (string Id, string? Signature)> calls = [];
  private int bytes;
  private bool discarded;

  internal void Discard() {
    discarded = true;
    details.Clear();
    calls.Clear();
    warnings.Flag(connection.IsGemini ? ProviderResponseWarningLocation.ChatToolCall : ProviderResponseWarningLocation.ChatChoiceDelta);
  }

  internal bool CaptureDetails(JsonElement delta) {
    if (!connection.IsOpenRouter || discarded || !delta.TryGetProperty("reasoning_details", out var items) ||
        items.ValueKind == JsonValueKind.Null) return false;
    if (items.ValueKind != JsonValueKind.Array || details.Count + items.GetArrayLength() > 64 || !Fits(items)) {
      Discard();
      return false;
    }
    foreach (var item in items.EnumerateArray()) {
      if (!IsCompleteDetail(item)) {
        Discard();
        return false;
      }
      details.Add(item.Clone());
    }
    return true;
  }

  private bool IsCompleteDetail(JsonElement item) {
    if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("type", out var type) ||
        type.ValueKind != JsonValueKind.String || !item.TryGetProperty("index", out var index) ||
        index.ValueKind != JsonValueKind.Number || !index.TryGetInt32(out int position) || position != details.Count) return false;
    string? field = type.GetString() switch {
      "reasoning.text" => "text",
      "reasoning.summary" => "summary",
      "reasoning.encrypted" => "data",
      _ => null
    };
    if (field is null || !item.TryGetProperty(field, out var value) || value.ValueKind != JsonValueKind.String || value.ValueEquals(""))
      return false;
    if (item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String &&
        details.Any(prior => prior.TryGetProperty("id", out var seen) && seen.ValueKind == JsonValueKind.String && seen.ValueEquals(id.GetString())))
      return false;
    foreach (var property in item.EnumerateObject()) {
      if (property.NameEquals("type") || property.NameEquals("index") || property.NameEquals(field)) continue;
      if (property.Name is not ("id" or "format" or "signature") ||
          property.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)) return false;
    }
    return true;
  }

  internal bool CaptureCall(JsonElement call) {
    if (!connection.IsGemini || discarded) return false;
    bool hasExtra = call.TryGetProperty("extra_content", out var extra) && extra.ValueKind != JsonValueKind.Null;
    bool hasId = call.TryGetProperty("id", out var id) && id.ValueKind != JsonValueKind.Null;
    if (!hasExtra && !hasId) return false;
    if (!call.TryGetProperty("index", out var value) || value.ValueKind != JsonValueKind.Number ||
        !value.TryGetInt32(out int index) || index is < 0 or >= LlmToolCall.MaxPerResponse) {
      Discard();
      return false;
    }
    var previous = calls.GetValueOrDefault(index);
    string? key = hasId && id.ValueKind == JsonValueKind.String ? id.GetString() : previous.Id;
    if (string.IsNullOrWhiteSpace(key) || key.Length > 256 || previous.Id is not null && previous.Id != key ||
        hasId && (id.ValueKind != JsonValueKind.String || calls.Any(pair => pair.Key != index && pair.Value.Id == key))) {
      Discard();
      return false;
    }
    if (!hasExtra) {
      calls[index] = (key, previous.Signature);
      return false;
    }
    if (previous.Signature is not null || !Fits(extra) || extra.ValueKind != JsonValueKind.Object ||
        extra.GetPropertyCount() != 1 || !extra.TryGetProperty("google", out var google) || google.ValueKind != JsonValueKind.Object ||
        google.GetPropertyCount() != 1 || !google.TryGetProperty("thought_signature", out var signature) ||
        signature.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(signature.GetString())) {
      Discard();
      return false;
    }
    calls[index] = (key, signature.GetString());
    return true;
  }

  private bool Fits(JsonElement value) {
    bytes += JsonMarshal.GetRawUtf8Value(value).Length;
    return bytes <= MaximumBytes;
  }

  internal void Apply(AssistantChatMessage message) {
    if (details.Count > 0)
      message.Patch.Set("$.reasoning_details"u8, JsonSerializer.SerializeToUtf8Bytes(details));
    foreach (var (id, signature) in calls.Values) {
      if (signature is null) continue;
      // The SDK can assemble parallel calls in a different order. IDs have already been checked for uniqueness.
      var call = message.ToolCalls.FirstOrDefault(candidate => candidate.Id == id);
      if (call is null) warnings.Flag(ProviderResponseWarningLocation.ChatToolCall);
      else call.Patch.Set("$.extra_content"u8, JsonSerializer.SerializeToUtf8Bytes(new { google = new { thought_signature = signature } }));
    }
  }
}

#pragma warning restore SCME0001
