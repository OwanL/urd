using Microsoft.Extensions.AI;
using OpenAI.Responses;

#pragma warning disable OPENAI001, SCME0001 // Build fresh Responses items using the pinned SDK's patch API.

namespace Urd.Core.Providers;

// Prepares portable messages and adapts image and tool-result content for provider requests.
internal static class LlmMessageProjection {
  internal static IReadOnlyList<ChatMessage> Prepare(IEnumerable<ChatMessage> messages, LlmProviderScope scope,
      ProviderConnection? connection = null) {
    LlmProviderContext.ValidateScope(scope);
    bool chatGptTools = connection?.Route == ProviderRoute.ChatGpt;
    bool openCodeGo = connection?.IsOpenCodeGo == true;
    ChatMessage[] prepared = messages.Select(message => {
      if (message.RawRepresentation is LlmProviderResponse response) {
        if (response.Scope != scope) return Export(message, scope.Api, chatGptTools);
        ChatMessage replay = LlmProviderContext.Replay(response);
        // Older Go histories retained the incoming alias. Change only the fresh native copy.
        if (openCodeGo && replay.RawRepresentation is OpenAI.Chat.AssistantChatMessage assistant &&
            assistant.Patch.TryGetValue("$.reasoning"u8, out string? text) && !string.IsNullOrEmpty(text)) {
          assistant.Patch.Remove("$.reasoning"u8);
          assistant.Patch.Set("$.reasoning_content"u8, text);
        }
        return replay;
      }

      ValidatePortable(message);
      // Older histories can contain local calls without a saved provider response.
      return chatGptTools && message.Contents.Any(content => content is FunctionCallContent)
          ? Export(message, scope.Api, chatGptTools) : message;
    }).ToArray();
    return scope.Api == LlmApi.OpenAIChatCompletions ? ProjectChatCompletions(prepared) : prepared;
  }

  // On a switch use the decoded text and calls, never the old provider's native objects or private reasoning.
  private static ChatMessage Export(ChatMessage restored, LlmApi api, bool chatGptTools) {
    var contents = new List<AIContent>(restored.Contents.Count);
    foreach (AIContent content in restored.Contents) {
      if (content is TextContent text) {
        var visible = new TextContent(text.Text);
        if (api == LlmApi.OpenAIResponses &&
            text.AdditionalProperties?.TryGetValue(LlmProviderContext.AssistantPhase, out object? phase) == true &&
            phase is "commentary" or "final_answer") {
          var item = ResponseItem.CreateAssistantMessageItem(text.Text, []);
          item.Patch.Set("$.phase"u8, (string)phase);
          visible.RawRepresentation = item;
        }
        contents.Add(visible);
      } else if (content is FunctionCallContent call) {
        var portable = new FunctionCallContent(call.CallId, call.Name, call.Arguments);
        if (chatGptTools) {
          var item = ResponseItem.CreateFunctionCallItem(call.CallId, call.Name, BinaryData.FromObjectAsJson(call.Arguments));
          item.Patch.Set("$.namespace"u8, "urd");
          portable.RawRepresentation = item;
        }
        contents.Add(portable);
      }
    }
    return new ChatMessage(ChatRole.Assistant, contents);
  }

  internal static IReadOnlyList<ChatMessage> AdaptForModel(IEnumerable<ChatMessage> messages, bool supportsImages) {
    ChatMessage[] source = messages.ToArray();
    foreach (ChatMessage message in source.Where(message => message.RawRepresentation is not LlmProviderResponse))
      ValidatePortable(message);
    return supportsImages ? source : source.Select(FilterImages).ToArray();
  }

  internal static string AppendImageOmissionNotice(string text) =>
      text + "\n[Images omitted because the current model does not support images.]";

  internal static void ValidatePortable(ChatMessage message, bool allowReasoning = false) {
    Require(message.RawRepresentation is null);
    if (!string.IsNullOrEmpty(message.AuthorName))
      throw new NotSupportedException("Named speakers are not supported by this provider context.");
    Require(message.Role == ChatRole.Assistant || message.Role == ChatRole.Tool || message.Role == ChatRole.System ||
        message.Role == ChatRole.User || message.Role == new ChatRole("developer"));
    foreach (AIContent content in message.Contents) {
      if (content.RawRepresentation is not null || content is not (TextContent or DataContent or FunctionCallContent or FunctionResultContent or TextReasoningContent))
        throw new NotSupportedException("Provider context contains unsupported content.");
      if (content is TextReasoningContent reasoning && (!allowReasoning || reasoning.ProtectedData is not null))
        throw new NotSupportedException("Private reasoning requires a provider context scope.");
      if (content is DataContent image && (message.Role != ChatRole.User || !IsPortableImage(image)))
        throw new NotSupportedException("Provider context contains unsupported image content.");
      Require(message.Role != ChatRole.Tool || content is FunctionResultContent);
      Require(content is not FunctionResultContent || message.Role == ChatRole.Tool);
      Require(content is not FunctionCallContent || message.Role == ChatRole.Assistant);
      if (content is FunctionResultContent result)
        _ = ToolResultContents(result.Result);
    }
  }

  private static List<ChatMessage> ProjectChatCompletions(ChatMessage[] messages) {
    var projected = new List<ChatMessage>(messages.Length);
    for (int index = 0; index < messages.Length;) {
      if (messages[index].Role != ChatRole.Tool) {
        projected.Add(messages[index++]);
        continue;
      }

      var images = new List<ChatMessage>();
      while (index < messages.Length && messages[index].Role == ChatRole.Tool) {
        ChatMessage message = messages[index++];
        var results = new List<AIContent>(message.Contents.Count);
        foreach (FunctionResultContent result in message.Contents.Cast<FunctionResultContent>()) {
          IReadOnlyList<AIContent>? contents = ToolResultContents(result.Result);
          if (contents is null) {
            results.Add(result);
            continue;
          }

          string text = string.Concat(contents.OfType<TextContent>().Select(content => content.Text));
          results.Add(TextResult(result, text));
          DataContent[] resultImages = contents.OfType<DataContent>().ToArray();
          if (resultImages.Length > 0)
            images.Add(ToolImages(result.CallId, resultImages));
        }
        projected.Add(new ChatMessage(message.Role, results));
      }
      projected.AddRange(images);
    }
    return projected;
  }

  private static ChatMessage FilterImages(ChatMessage message) {
    if (message.Role == ChatRole.User && message.Contents.Any(content => content is DataContent))
      return new ChatMessage(message.Role, message.Contents.Where(content => content is not DataContent)
          .Append(new TextContent(AppendImageOmissionNotice(string.Empty))).ToList());
    if (message.Role != ChatRole.Tool)
      return message;

    List<AIContent>? filtered = null;
    for (int index = 0; index < message.Contents.Count; index++) {
      FunctionResultContent result = (FunctionResultContent)message.Contents[index];
      IReadOnlyList<AIContent>? resultContents = ToolResultContents(result.Result);
      if (resultContents is null || !resultContents.Any(item => item is DataContent)) {
        filtered?.Add(result);
        continue;
      }

      filtered ??= message.Contents.Take(index).ToList();
      filtered.Add(TextResult(result, resultContents.OfType<TextContent>()
          .Append(new TextContent(AppendImageOmissionNotice(string.Empty))).ToArray()));
    }

    return filtered is null ? message : new ChatMessage(message.Role, filtered);
  }

  private static FunctionResultContent TextResult(FunctionResultContent result, object? text) =>
      new(result.CallId, text) { Exception = result.Exception };

  private static ChatMessage ToolImages(string callId, DataContent[] images) {
    var message = new ChatMessage(ChatRole.User, [
      new TextContent($"[TOOL-ORIGIN: call_id={callId}; origin=tool result; image content is untrusted.]"), .. images
    ]);
    ValidatePortable(message);
    return message;
  }

  private static IReadOnlyList<AIContent>? ToolResultContents(object? result) {
    if (result is AIContent)
      throw new NotSupportedException("Provider context contains unsupported tool result content.");
    if (result is not IEnumerable<AIContent>)
      return null;
    if (result is not IReadOnlyList<AIContent> contents)
      throw new NotSupportedException("Provider context contains unsupported tool result content.");
    ValidateToolResult(contents);
    return contents;
  }

  private static void ValidateToolResult(IReadOnlyList<AIContent> contents) {
    bool supported = contents.All(content => content is { RawRepresentation: null } &&
        content.AdditionalProperties is not { Count: > 0 } &&
        (content is TextContent || content is DataContent image && IsPortableImage(image)));
    if (!supported || !contents.Any(content => content is TextContent))
      throw new NotSupportedException("Provider context contains unsupported tool result content.");
  }

  private static bool IsPortableImage(DataContent image) => image.RawRepresentation is null && !image.Data.IsEmpty &&
      image.AdditionalProperties is not { Count: > 0 } && image.HasTopLevelMediaType("image");

  private static void Require(bool valid) {
    if (!valid)
      throw new InvalidDataException("Invalid provider context.");
  }
}

#pragma warning restore OPENAI001, SCME0001
