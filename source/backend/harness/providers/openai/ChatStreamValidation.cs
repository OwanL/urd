using System.Text.Json;
using OpenAI.Chat;

#pragma warning disable SCME0001 // Inspect fields retained by the pinned SDK but not exposed by MEAI.

namespace Urd.Core.Providers;

// Validate the native envelope before publishing even a usage snapshot. Compatible servers
// can report running totals before the finish; only the final accounting is exclusive.
internal sealed class ChatStreamValidation(bool openRouter) {
  private bool started;
  private string? id;
  private string? model;
  private ChatFinishReason? finish;
  private string? nativeFinish;

  internal bool HasIdentity => !string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(model);
  internal bool Finished => finish is not null;
  internal bool HasFinalUsage { get; private set; }

  internal ProviderFailure? Validate(StreamingChatCompletionUpdate chunk, out JsonElement delta) {
    delta = default;
    // An error can be the first identified frame, or an anonymous event in an existing stream.
    if (!started) {
      id = chunk.CompletionId;
      model = chunk.Model;
      started = true;
    }
    if (chunk.Patch.TryGetJson("$.error"u8, out var error) && !error.Span.SequenceEqual("null"u8))
      return ProviderFailure.InvalidProviderResponse;
    if (id != chunk.CompletionId || model != chunk.Model) throw Invalid("chat response identity mismatch");
    if (chunk.Patch.TryGetJson("$.choices[1]"u8, out _)) throw Invalid("unexpected chat choice");
    // Reading the whole choices array makes the SDK reserialize it. Read just the selected
    // choice once and share its delta with reasoning, warning and replay handling.
    bool hasChoice = chunk.Patch.TryGetJson("$.choices[0]"u8, out var json);
    string? nativeReason = null;
    bool indexed = false;
    if (hasChoice) {
      var choice = ReadChoice(json);
      indexed = choice.TryGetProperty("index", out var index);
      if (indexed && (index.ValueKind != JsonValueKind.Number || !index.TryGetInt32(out int value) || value != 0))
        throw Invalid("unexpected chat choice");
      choice.TryGetProperty("delta", out delta);
      if (choice.TryGetProperty("native_finish_reason", out var reason) && reason.ValueKind != JsonValueKind.Null)
        nativeReason = reason.ValueKind == JsonValueKind.String ? reason.GetString() : throw Invalid("invalid native chat finish");
      if (HasError(choice) || HasError(delta) || nativeReason == "error") return ProviderFailure.InvalidProviderResponse;
    }
    if (chunk.FinishReason is { } terminal) {
      if (Finished && !(openRouter && indexed && HasIdentity &&
          terminal == finish && nativeReason == nativeFinish && chunk.Usage is not null && EmptyDelta(delta)))
        throw Invalid("duplicate chat finish");
      finish = terminal;
      nativeFinish = nativeReason;
      // A negative finish can still carry provisional counts. Prefer a matching final trailer.
      if (terminal != ChatFinishReason.Stop && terminal != ChatFinishReason.ToolCalls) return ProviderFailure.IncompleteResponse;
    }
    if (Finished && chunk.Usage is not null) {
      if (HasFinalUsage) throw Invalid("duplicate chat usage");
      if (chunk.FinishReason is null && hasChoice) throw Invalid("unexpected chat usage");
      HasFinalUsage = true;
    }
    return null;
  }

  private static JsonElement ReadChoice(ReadOnlyMemory<byte> json) {
    // A single choice can carry the entire message. Bound its framing too, before allocating a DOM.
    if (json.Length > LlmProviderContext.MaximumEnvelopeBytes) throw Invalid("chat choice size limit exceeded");
    try {
      var choice = JsonElement.Parse(json.Span, new JsonDocumentOptions { AllowDuplicateProperties = false });
      return choice.ValueKind == JsonValueKind.Object ? choice : throw Invalid("invalid chat choice");
    } catch (JsonException) {
      throw Invalid("invalid chat choice");
    }
  }

  private static bool HasError(JsonElement element) => element.ValueKind == JsonValueKind.Object &&
      element.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null;

  private static bool EmptyDelta(JsonElement delta) =>
      delta.ValueKind == JsonValueKind.Object && delta.EnumerateObject().All(field =>
          field.Value.ValueKind == JsonValueKind.String && (field.NameEquals("content") && field.Value.ValueEquals("") ||
            field.NameEquals("role") && field.Value.ValueEquals("assistant")));

  private static ProviderOperationException Invalid(string reason) => new(ProviderFailure.InvalidProviderResponse, reason);
}

#pragma warning restore SCME0001
