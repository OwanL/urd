using System.Runtime.InteropServices;
using System.Text.Json;

namespace Urd.Core.Providers;

internal static class ChatResponseWarnings {
  private const int maximumDeltaBytes = 64 * 1024;
  private const int maximumToolCalls = 32;
  private static readonly string[] deltaFields = ["role", "content", "refusal", "audio", "tool_calls", "reasoning", "reasoning_content"];
  private static readonly string[] copilotDeltaFields = [.. deltaFields, "reasoning_text", "reasoning_opaque"];
  private static readonly string[] routerDeltaFields = [.. deltaFields, "reasoning_details"];
  private static readonly string[] toolFields = ["index", "type", "id", "function"];
  private static readonly string[] geminiToolFields = [.. toolFields, "extra_content"];
  private static readonly string[] functionFields = ["name", "arguments"];

  internal static void Inspect(JsonElement delta, ProviderRoute route, ProviderResponseWarningDetector warnings,
      ChatReplayCapture? replay) {
    if (delta.ValueKind != JsonValueKind.Object || warnings.HasWarning && replay is null) return;
    if (JsonMarshal.GetRawUtf8Value(delta).Length > maximumDeltaBytes) {
      replay?.Discard();
      return;
    }

    // Reuse the bounded warning scan for supported replay extensions, even after an unrelated warning.
    var fields = route == ProviderRoute.GitHubCopilot ? copilotDeltaFields : deltaFields;
    if (replay?.CaptureDetails(delta) == true) fields = routerDeltaFields;
    warnings.Inspect(delta, ProviderResponseWarningLocation.ChatChoiceDelta, fields);
    if (warnings.HasWarning && replay is null || !delta.TryGetProperty("tool_calls", out var calls) ||
        calls.ValueKind != JsonValueKind.Array) return;

    int inspected = 0;
    foreach (JsonElement call in calls.EnumerateArray()) {
      if (++inspected > maximumToolCalls) {
        replay?.Discard();
        break;
      }
      if (call.ValueKind != JsonValueKind.Object) continue;
      bool signature = replay?.CaptureCall(call) == true;
      warnings.Inspect(call, ProviderResponseWarningLocation.ChatToolCall, signature ? geminiToolFields : toolFields);
      if (call.TryGetProperty("function", out var function))
        warnings.Inspect(function, ProviderResponseWarningLocation.ChatToolCallFunction, functionFields);
    }
  }
}
