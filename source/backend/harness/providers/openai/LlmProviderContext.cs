using System.Buffers;
using System.ClientModel.Primitives;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenAI.Chat;
using OpenAI.Responses;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

#pragma warning disable OPENAI001, SCME0001 // The pinned SDK's native persistence and patch APIs.

namespace Urd.Core.Providers;

internal static class LlmProviderContext {
  internal const int MaximumOutputBytes = 16 * 1024 * 1024;
  // Leave room for framing in the native response and the stored JSON envelope.
  internal const int MaximumEnvelopeBytes = MaximumOutputBytes + 1024 * 1024;
  internal const string AssistantPhase = "urd.assistant.phase";
  private const string ResponseKey = "urd.providerResponse";

  internal static LlmProviderResponse? GetResponse(ChatResponseUpdate update) =>
      update.AdditionalProperties?.TryGetValue(ResponseKey, out object? value) == true
          ? value as LlmProviderResponse : null;

  internal static void SetResponse(ChatResponseUpdate update, LlmProviderResponse response) =>
      (update.AdditionalProperties ??= [])[ResponseKey] = response;

  internal static ChatMessage Restore(LlmProviderResponse response) => Read(response, nativeReplay: false);

  internal static ChatMessage Replay(LlmProviderResponse response) => Read(response, nativeReplay: true);

  internal static LlmProviderResponse CaptureResponses(LlmProviderScope scope, IReadOnlyList<BinaryData> items) {
    ValidateScope(scope);
    Require(scope.Api == LlmApi.OpenAIResponses);
    long outputBytes = items.Sum(item => (long)item.ToMemory().Length);
    CheckSize(outputBytes, MaximumOutputBytes);
    // Leave space for the fixed envelope and one separator per item.
    var envelope = new ArrayBufferWriter<byte>((int)outputBytes + items.Count + 64);
    using (var writer = new Utf8JsonWriter(envelope)) {
      writer.WriteStartObject();
      writer.WriteNumber("version", 1);
      writer.WriteStartArray("items");
      foreach (BinaryData data in items)
        writer.WriteRawValue(data.ToMemory().Span);
      writer.WriteEndArray();
      writer.WriteEndObject();
    }
    return Freeze(scope, envelope);
  }

  internal static LlmProviderResponse CaptureChat(LlmProviderScope scope, ChatMessage message,
      string reasoningField = "reasoning_content", string? reasoningOpaque = null, ChatReplayCapture? replay = null) {
    ValidateScope(scope);
    ReadOnlySpan<byte> reasoningPath = reasoningField switch {
      "reasoning_content" => "$.reasoning_content"u8,
      "reasoning" => "$.reasoning"u8,
      "reasoning_text" => "$.reasoning_text"u8,
      _ => throw new InvalidDataException("Invalid provider context.")
    };
    Require(scope.Api == LlmApi.OpenAIChatCompletions && message.Role == ChatRole.Assistant);
    AssistantChatMessage native;
    if (message.RawRepresentation is AssistantChatMessage assistant) {
      native = assistant;
    } else {
      LlmMessageProjection.ValidatePortable(message, allowReasoning: true);
      native = new AssistantChatMessage(message.Contents.OfType<TextContent>()
          .Select(text => ChatMessageContentPart.CreateTextPart(text.Text)));
      foreach (FunctionCallContent call in message.Contents.OfType<FunctionCallContent>()) {
        Require(!call.InformationalOnly && call.Exception is null);
        native.ToolCalls.Add(ChatToolCall.CreateFunctionToolCall(call.CallId, call.Name,
            BinaryData.FromBytes(JsonSerializer.SerializeToUtf8Bytes(call.Arguments ?? new Dictionary<string, object?>()))));
      }
      string reasoning = string.Concat(message.Contents.OfType<TextReasoningContent>().Select(content => content.Text));
      if (reasoning.Length != 0)
        native.Patch.Set(reasoningPath, reasoning);
      if (!string.IsNullOrEmpty(reasoningOpaque))
        native.Patch.Set("$.reasoning_opaque"u8, reasoningOpaque);
      replay?.Apply(native);
    }

    BinaryData data = ModelReaderWriter.Write(native);
    CheckSize(data.ToMemory().Length, MaximumOutputBytes);
    var envelope = new ArrayBufferWriter<byte>(data.ToMemory().Length + 64);
    using (var writer = new Utf8JsonWriter(envelope)) {
      writer.WriteStartObject();
      writer.WriteNumber("version", 1);
      writer.WritePropertyName("message");
      writer.WriteRawValue(data.ToMemory().Span);
      writer.WriteEndObject();
    }
    return Freeze(scope, envelope);
  }

  internal static LlmProviderResponse CaptureAnthropic(LlmProviderScope scope, IReadOnlyList<JsonElement> blocks) {
    ValidateScope(scope);
    Require(scope.Api == LlmApi.AnthropicMessages);
    var envelope = new ArrayBufferWriter<byte>();
    using (var writer = new Utf8JsonWriter(envelope)) {
      writer.WriteStartObject();
      writer.WriteNumber("version", 1);
      writer.WriteStartArray("blocks");
      long outputBytes = 0;
      foreach (JsonElement block in blocks) {
        outputBytes += JsonMarshal.GetRawUtf8Value(block).Length;
        CheckSize(outputBytes, MaximumOutputBytes);
        block.WriteTo(writer);
      }
      writer.WriteEndArray();
      writer.WriteEndObject();
    }
    return Freeze(scope, envelope);
  }

  private static LlmProviderResponse Freeze(LlmProviderScope scope, ArrayBufferWriter<byte> envelope) {
    CheckSize(envelope.WrittenCount, MaximumEnvelopeBytes);
    var response = new LlmProviderResponse(scope, Encoding.UTF8.GetString(envelope.WrittenSpan));
    _ = Restore(response);
    return response;
  }

  private static ChatMessage Read(LlmProviderResponse response, bool nativeReplay) {
    try {
      CheckSize(Encoding.UTF8.GetByteCount(response.Json), MaximumEnvelopeBytes);
      using JsonDocument document = JsonDocument.Parse(response.Json);
      JsonElement root = document.RootElement;
      Require(root.GetProperty("version").GetInt32() == 1);
      ValidateScope(response.Scope);
      var message = new ChatMessage(ChatRole.Assistant, new List<AIContent>());
      if (response.Scope.Api == LlmApi.OpenAIResponses) {
        JsonElement items = root.GetProperty("items");
        Require(items.ValueKind == JsonValueKind.Array);
        foreach (JsonElement item in items.EnumerateArray()) {
          Require(item.ValueKind == JsonValueKind.Object);
          if (nativeReplay) {
            _ = RequiredString(item, "type");
            ResponseItem raw = ModelReaderWriter.Read<ResponseItem>(CopyJson(item))!;
            message.Contents.Add(new AIContent { RawRepresentation = raw });
          } else {
            ExtractResponseItem(item, message.Contents);
          }
        }
      } else if (response.Scope.Api == LlmApi.AnthropicMessages) {
        JsonElement blocks = root.GetProperty("blocks");
        foreach (JsonElement block in blocks.EnumerateArray())
          AnthropicContentBlock.Restore(block, message.Contents);
        if (nativeReplay) message.RawRepresentation = blocks.Clone();
      } else {
        Require(response.Scope.Api == LlmApi.OpenAIChatCompletions);
        JsonElement item = root.GetProperty("message");
        ExtractChat(item, message.Contents);
        if (nativeReplay)
          message.RawRepresentation = ModelReaderWriter.Read<AssistantChatMessage>(CopyJson(item));
      }
      if (!nativeReplay)
        message.RawRepresentation = response;
      return message;
    } catch (Exception error) when (error is JsonException or InvalidOperationException or
        KeyNotFoundException or ArgumentException or FormatException) {
      // Never include provider payloads in exception messages or inner exceptions.
      throw new InvalidDataException("Invalid provider context.");
    }
  }

  // The SDK may retain these bytes beyond the lifetime of the owning JsonDocument.
  private static BinaryData CopyJson(JsonElement item) => BinaryData.FromBytes(JsonMarshal.GetRawUtf8Value(item).ToArray());

  private static void ExtractResponseItem(JsonElement item, IList<AIContent> contents) {
    switch (RequiredString(item, "type")) {
      case "message":
        ExtractResponseMessage(item, contents);
        break;
      case "function_call":
        // Only bare functions and Urd's ChatGPT namespace identify a local tool. A foreign
        // namespace must not become a same-named local call when the destination changes.
        bool local = !item.TryGetProperty("namespace", out JsonElement ns) || ns.ValueKind == JsonValueKind.Null ||
            (ns.ValueKind == JsonValueKind.String && ns.ValueEquals("urd"));
        contents.Add(local ? ReadCall(item, RequiredString(item, "call_id")) : new AIContent());
        break;
      case "reasoning":
        contents.Add(ReadReasoning(item));
        break;
      default:
        contents.Add(new AIContent());
        break;
    }
  }

  private static void ExtractResponseMessage(JsonElement item, IList<AIContent> contents) {
    if (RequiredString(item, "role") != "assistant") {
      contents.Add(new AIContent());
      return;
    }

    JsonElement parts = item.GetProperty("content");
    string? phase = item.TryGetProperty("phase", out JsonElement value) && value.ValueKind == JsonValueKind.String
        ? value.GetString() : null;
    // Phase belongs to the whole message, not to the response or to each text fragment.
    if (phase is "commentary" or "final_answer" && parts.GetArrayLength() > 0 &&
        parts.EnumerateArray().All(part => RequiredString(part, "type") == "output_text")) {
      string text = string.Concat(parts.EnumerateArray().Select(part => RequiredString(part, "text", allowEmpty: true)));
      contents.Add(new TextContent(text) { AdditionalProperties = new() { [AssistantPhase] = phase } });
      return;
    }

    foreach (JsonElement part in parts.EnumerateArray())
      contents.Add(RequiredString(part, "type") == "output_text"
          ? new TextContent(RequiredString(part, "text", allowEmpty: true)) : new AIContent());
  }

  private static TextReasoningContent ReadReasoning(JsonElement item) {
    var reasoning = new StringBuilder();
    foreach (JsonElement summary in item.GetProperty("summary").EnumerateArray()) {
      Require(RequiredString(summary, "type") == "summary_text");
      reasoning.Append(RequiredString(summary, "text", allowEmpty: true));
    }
    return new TextReasoningContent(reasoning.ToString()) {
      ProtectedData = item.TryGetProperty("encrypted_content", out JsonElement encrypted) &&
          encrypted.ValueKind != JsonValueKind.Null ? encrypted.GetString() : null
    };
  }

  private static void ExtractChat(JsonElement item, IList<AIContent> contents) {
    Require(RequiredString(item, "role") == "assistant");
    foreach (string unsupported in new[] { "name", "refusal", "function_call", "audio" })
      Require(!item.TryGetProperty(unsupported, out JsonElement value) || value.ValueKind == JsonValueKind.Null);

    if (item.TryGetProperty("content", out JsonElement content) && content.ValueKind != JsonValueKind.Null)
      ExtractChatText(content, contents);
    if (item.TryGetProperty("tool_calls", out JsonElement calls) && calls.ValueKind != JsonValueKind.Null)
      ExtractChatCalls(calls, contents);
    string? reasoning = null;
    foreach (string field in new[] { "reasoning_content", "reasoning", "reasoning_text" }) {
      if (!item.TryGetProperty(field, out JsonElement value) || value.ValueKind == JsonValueKind.Null) continue;
      Require(value.ValueKind == JsonValueKind.String);
      string? text = value.GetString();
      if (string.IsNullOrEmpty(text)) continue;
      Require(reasoning is null);
      reasoning = text;
    }
    string? opaque = item.TryGetProperty("reasoning_opaque", out JsonElement signature) ? signature.GetString() : null;
    if (string.IsNullOrEmpty(opaque)) opaque = null;
    if (reasoning is not null || opaque is not null)
      contents.Add(new TextReasoningContent(reasoning) { ProtectedData = opaque });
  }

  private static void ExtractChatText(JsonElement content, IList<AIContent> contents) {
    if (content.ValueKind == JsonValueKind.String) {
      contents.Add(new TextContent(content.GetString()));
      return;
    }
    foreach (JsonElement part in content.EnumerateArray()) {
      Require(RequiredString(part, "type") == "text");
      contents.Add(new TextContent(RequiredString(part, "text", allowEmpty: true)));
    }
  }

  private static void ExtractChatCalls(JsonElement calls, IList<AIContent> contents) {
    foreach (JsonElement call in calls.EnumerateArray()) {
      Require(RequiredString(call, "type") == "function");
      JsonElement function = call.GetProperty("function");
      contents.Add(ReadCall(function, RequiredString(call, "id")));
    }
  }

  private static FunctionCallContent ReadCall(JsonElement item, string id) {
    using JsonDocument arguments = JsonDocument.Parse(RequiredString(item, "arguments"));
    Require(arguments.RootElement.ValueKind == JsonValueKind.Object);
    var values = new Dictionary<string, object?>(StringComparer.Ordinal);
    foreach (JsonProperty property in arguments.RootElement.EnumerateObject())
      values.Add(property.Name, property.Value.Clone());
    return new FunctionCallContent(id, RequiredString(item, "name"), values);
  }

  internal static void ValidateScope(LlmProviderScope scope) {
    Require(scope.Generation >= 0 && scope.ConnectionId != Guid.Empty);
    Require(scope.Api is LlmApi.OpenAIResponses or LlmApi.OpenAIChatCompletions or LlmApi.AnthropicMessages);
    Require(!string.IsNullOrWhiteSpace(scope.ModelId) && scope.ModelId.Length <= 256 && !scope.ModelId.Any(char.IsControl));
  }

  private static string RequiredString(JsonElement value, string name, bool allowEmpty = false) {
    string? result = value.GetProperty(name).GetString();
    Require(result is not null && (allowEmpty || !string.IsNullOrWhiteSpace(result)));
    return result!;
  }

  private static void Require(bool valid) {
    if (!valid)
      throw new InvalidDataException("Invalid provider context.");
  }

  private static void CheckSize(long size, int limit) {
    if (size > limit)
      throw new InvalidDataException($"Provider context exceeds the {limit / (1024 * 1024)} MiB limit.");
  }
}

#pragma warning restore OPENAI001, SCME0001
