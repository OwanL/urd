using System.Text.Json;
using OpenAI.Chat;

#pragma warning disable SCME0001 // Read the selected delta retained by the pinned SDK.

namespace Urd.Core.Providers;

internal static class ChatResponseWarnings {
  private const int maximumDeltaBytes = 64 * 1024;
  private const int maximumToolCalls = 32;
  private static readonly string[] deltaFields = ["role", "content", "refusal", "audio", "tool_calls", "reasoning", "reasoning_content"];
  private static readonly string[] copilotDeltaFields = [.. deltaFields, "reasoning_text", "reasoning_opaque"];
  private static readonly string[] toolFields = ["index", "type", "id", "function"];
  private static readonly string[] functionFields = ["name", "arguments"];

  internal static void Inspect(StreamingChatCompletionUpdate native, ProviderRoute route, ProviderResponseWarningDetector warnings) {
    if (warnings.HasWarning || !native.Patch.TryGetJson("$.choices[0].delta"u8, out var json) || json.Length > maximumDeltaBytes)
      return;

    // This scan never adds validation. The SDK owns decoding; skip shapes its patch cannot expose as JSON.
    JsonDocument document;
    try {
      document = JsonDocument.Parse(json);
    } catch (JsonException) {
      return;
    }
    using (document) {
      JsonElement delta = document.RootElement;
      warnings.Inspect(delta, ProviderResponseWarningLocation.ChatChoiceDelta,
          route == ProviderRoute.GitHubCopilot ? copilotDeltaFields : deltaFields);
      if (warnings.HasWarning || delta.ValueKind != JsonValueKind.Object ||
          !delta.TryGetProperty("tool_calls", out var calls) || calls.ValueKind != JsonValueKind.Array) return;

      int inspected = 0;
      foreach (JsonElement call in calls.EnumerateArray()) {
        if (++inspected > maximumToolCalls || warnings.HasWarning) break;
        warnings.Inspect(call, ProviderResponseWarningLocation.ChatToolCall, toolFields);
        if (call.ValueKind == JsonValueKind.Object && call.TryGetProperty("function", out var function))
          warnings.Inspect(function, ProviderResponseWarningLocation.ChatToolCallFunction, functionFields);
      }
    }
  }
}

#pragma warning restore SCME0001
