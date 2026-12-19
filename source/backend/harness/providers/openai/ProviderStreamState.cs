using System.ClientModel.Primitives;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenAI.Chat;
using OpenAI.Responses;
using Urd.Core.Execution;
using ChatFinishReason = Microsoft.Extensions.AI.ChatFinishReason;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

#pragma warning disable OPENAI001, MEAI001 // Native streaming updates from the pinned SDK.

namespace Urd.Core.Providers;

// Bounded completed state, never a transcript of streaming updates. Native terminals authorize completion.
internal sealed class ProviderStreamState(LlmProviderScope scope, IEnumerable<AITool>? tools, ProviderConnection connection,
    ProviderCredentials? credentials, ToolDraftBuffer? drafts = null, Task? backgroundResult = null) {
  private const int BackgroundReasoningThreshold = 128;
  private const int MaximumOutputBytes = LlmProviderContext.MaximumOutputBytes;
  private readonly HashSet<string> allowedFunctions = tools?.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal) ?? [];
  private readonly Dictionary<int, BinaryData> completedItems = [];
  private readonly HashSet<int> chatCallIndexes = [];
  private readonly List<FunctionCallContent> chatCalls = [];
  private readonly ProviderToolDraftCapture? draftCapture = drafts is null ? null : new(drafts);
  private readonly ProviderResponseWarningDetector warnings = new(scope.Api);
  private readonly StringBuilder text = new();
  private readonly StringBuilder reasoning = new();
  private ChatReplayCapture? chatReplay;
  private ResponseItem[]? output;
  private BinaryData[]? encodedOutput;
  private ResponsesAnnotationObservations? annotations;
  private ChatResponseUpdate? terminal;
  private string? responseId;
  private bool allowFailureTrailer;
  private bool toolFinish;
  private string? reasoningField;
  private string? reasoningOpaque;
  private int contentBytes;
  private int completedBytes;
  private int consecutiveOpaqueItems;
  private int argumentBytes;

  internal bool InvalidArgumentsJson { get; private set; }
  internal ResponsesStreamError? ResponseFailure { get; private set; }

  internal ChatResponseUpdate? Accept(ChatResponseUpdate update, JsonElement chatDelta) {
    if (scope.Api == LlmApi.OpenAIResponses) AcceptResponses(update);
    else AcceptChat(update, chatDelta);
    if (ResponseFailure is not null) return null;
    foreach (var content in update.Contents) {
      switch (content) {
        case TextContent value:
          Count(value.Text);
          text.Append(value.Text);
          break;
        case TextReasoningContent value:
          Count(value.Text);
          Count(value.ProtectedData);
          reasoning.Append(value.Text);
          break;
        case FunctionCallContent call:
          ValidateCall(call);
          if (scope.Api == LlmApi.OpenAIChatCompletions) chatCalls.Add(call);
          break;
        case UsageContent:
          break;
        case AIContent when content.GetType() == typeof(AIContent) && scope.Api == LlmApi.OpenAIResponses:
          // Opaque native items live in the codec, not the portable streamed content.
          break;
        default:
          throw Invalid("unsupported streamed content type");
      }
    }
    update.Contents = update.Contents.Where(content => content is TextContent or TextReasoningContent or UsageContent).ToList();
    update.FinishReason = null;
    update.ConversationId = null;
    update.ContinuationToken = null;
    update.RawRepresentation = null;
    return update.Contents.Count == 0 ? null : update;
  }

  // Usage on incomplete responses is valuable, but it must belong to this exchange.
  internal void ValidateResponseEnvelope(object? native) {
    if (terminal is not null || ResponseFailure is not null) throw Invalid("response update after terminal");
    if (responseId is null) return;
    if (native is StreamingResponseCreatedUpdate ||
        native is StreamingResponseCompletedUpdate completed && completed.Response?.Id != responseId ||
        native is StreamingResponseIncompleteUpdate incomplete && incomplete.Response?.Id != responseId)
      throw Invalid("response ID mismatch");
  }

  private void AcceptResponses(ChatResponseUpdate update) {
    if (update.RawRepresentation is StreamingResponseOutputTextDeltaUpdate or StreamingResponseFunctionCallArgumentsDeltaUpdate
        or StreamingResponseReasoningTextDeltaUpdate or StreamingResponseReasoningSummaryTextDeltaUpdate)
      consecutiveOpaqueItems = 0;
    switch (update.RawRepresentation) {
      case StreamingResponseCreatedUpdate created:
        responseId = created.Response?.Id;
        break;
      case StreamingResponseCompletedUpdate completed:
        if (completed.Response?.Status != ResponseStatus.Completed) throw Invalid("response status is not completed");
        if (completed.Response.Error is not null) throw Invalid("completed response includes provider error");
        if (completed.Response.IncompleteStatusDetails is not null) throw Invalid("completed response includes incomplete details");
        output = completed.Response.OutputItems.ToArray();
        // Keep the exact bytes we validated for storage, without a UTF-16 copy or a third SDK serialization.
        encodedOutput = new BinaryData[output.Length];
        int bytes = 0;
        for (int index = 0; index < output.Length; index++) {
          BinaryData json = ModelReaderWriter.Write(output[index]);
          bytes = ValidateItem(json, index, bytes, "response-completed", out _);
          if (completedItems.Remove(index, out var previous) && !previous.ToMemory().Span.SequenceEqual(json.ToMemory().Span))
            throw Invalid("completed output item differs from streamed item");
          encodedOutput[index] = json;
        }
        if (completedItems.Count != 0) throw Invalid("output item index outside completed output");
        terminal = update;
        break;
      case StreamingResponseIncompleteUpdate:
        throw new ProviderOperationException(ProviderFailure.IncompleteResponse);
      case StreamingResponseFailedUpdate failed:
        Reject(ResponsesStreamError.Read(failed, credentials));
        break;
      case StreamingResponseErrorUpdate error:
        Reject(ResponsesStreamError.Read(error, credentials));
        allowFailureTrailer = true;
        break;
      case StreamingResponseOutputItemAddedUpdate added:
        draftCapture?.Added(added.OutputIndex, added.Item);
        break;
      case StreamingResponseOutputTextAnnotationAddedUpdate added:
        (annotations ??= new()).Observe(added);
        break;
      case StreamingResponseFunctionCallArgumentsDeltaUpdate delta:
        draftCapture?.Delta(delta);
        break;
      case StreamingResponseFunctionCallArgumentsDoneUpdate argumentsDone:
        draftCapture?.ArgumentsDone(argumentsDone);
        break;
      case StreamingResponseOutputItemDoneUpdate done:
        if (done.OutputIndex < 0) throw Invalid("negative output item index");
        BinaryData encoded = ModelReaderWriter.Write(done.Item);
        if (!completedItems.TryAdd(done.OutputIndex, encoded)) throw Invalid("duplicate output item index");
        completedBytes = ValidateItem(encoded, done.OutputIndex, completedBytes, "output-item-done", out bool opaque);
        // Count distinct streamed items, never deltas or the terminal replay. Long reasoning
        // alone isn't a reason to abandon an attempt: a saved result must change its input.
        consecutiveOpaqueItems = opaque ? consecutiveOpaqueItems + 1 : 0;
        if (connection.Route == ProviderRoute.ChatGpt && consecutiveOpaqueItems >= BackgroundReasoningThreshold
            && backgroundResult?.IsCompletedSuccessfully == true)
          throw new ProviderOperationException(ProviderFailure.InvalidProviderResponse,
              "Repeated opaque reasoning while a background result was ready.") { OpaqueReasoningItems = consecutiveOpaqueItems };
        draftCapture?.ItemDone(done.OutputIndex, done.Item);
        break;
      case null:
        throw Invalid("missing native response update");
    }
  }

  private void Reject(ResponsesStreamError error) {
    if (!error.MatchesResponse(responseId)) throw Invalid("response ID mismatch");
    ResponseFailure = error;
  }

  // Only a standalone error can be followed by a failure summary, never a second envelope.
  internal void AcceptFailureTrailer(object? update) {
    if (!allowFailureTrailer || ResponseFailure is null) throw Invalid("response update after terminal");
    var trailer = update switch {
      StreamingResponseErrorUpdate error => ResponsesStreamError.Read(error, credentials),
      StreamingResponseFailedUpdate failed when failed.Response?.Status == ResponseStatus.Failed &&
          !string.IsNullOrEmpty(failed.Response.Id) =>
          ResponsesStreamError.Read(failed, credentials),
      _ => null
    };
    if (trailer is null || !ResponseFailure.Matches(trailer, responseId)) throw Invalid("response update after terminal");
    allowFailureTrailer = false;
  }

  private void AcceptChat(ChatResponseUpdate update, JsonElement delta) {
    if (update.RawRepresentation is not StreamingChatCompletionUpdate native) {
      // The official adapter assembles function arguments after the native enumerator has closed.
      if (update.RawRepresentation is not null) throw Invalid("unexpected non-native chat update");
      if (update.Contents.Any(content => content is not FunctionCallContent))
        throw Invalid("unexpected content in adapted chat update");
      return;
    }
    AcceptChatReasoning(delta, update);
    string? opaque = connection.Route == ProviderRoute.GitHubCopilot ? ReadReasoning(delta, "reasoning_opaque") : null;
    bool hasContent = !string.IsNullOrEmpty(opaque) || native.ContentUpdate.Count != 0 || native.ToolCallUpdates.Count != 0 ||
        native.RefusalUpdate is not null || native.OutputAudioUpdate is not null ||
        update.Contents.Any(content => content is TextContent or TextReasoningContent);
    if (terminal is not null && (hasContent || delta.ValueKind == JsonValueKind.Object &&
        delta.TryGetProperty("reasoning_details", out var details) && details.ValueKind != JsonValueKind.Null))
      throw Invalid("chat content after finish");
    if (terminal is not null && native.FinishReason is not null) throw Invalid("duplicate chat finish");
    if (!string.IsNullOrEmpty(opaque)) {
      // Copilot sends a whole signature, not a text fragment. Keep it out of streamed content.
      Count(opaque);
      reasoningOpaque = opaque;
    }
    if (native.RefusalUpdate is not null) throw Invalid("unsupported refusal update");
    if (native.OutputAudioUpdate is not null) throw Invalid("unsupported audio update");
    foreach (var call in native.ToolCallUpdates) {
      if (call.Index < 0) throw Invalid("negative tool call index");
      if (call.Kind is { } kind && kind != ChatToolCallKind.Function) throw Invalid("unsupported tool call kind");
      // Empty argument fragments still allocate an assembly entry inside the official adapter.
      if (chatCallIndexes.Add(call.Index)) argumentBytes = Add(argumentBytes, 256, "tool call size limit exceeded");
      argumentBytes = Add(argumentBytes, call.FunctionArgumentsUpdate?.ToMemory().Length ?? 0, "tool call size limit exceeded");
      argumentBytes = Add(argumentBytes, Encoding.UTF8.GetByteCount(call.ToolCallId ?? "") + Encoding.UTF8.GetByteCount(call.FunctionName ?? ""),
          "tool call size limit exceeded");
      draftCapture?.ChatDelta(call.Index, call.ToolCallId, call.FunctionName, call.FunctionArgumentsUpdate?.ToMemory() ?? default);
    }
    if (chatReplay is null && (connection.IsOpenRouter || connection.IsGemini))
      chatReplay = new(connection, warnings);
    ChatResponseWarnings.Inspect(delta, connection.Route, warnings, chatReplay);
    if (native.FinishReason is not { } finish) return;
    if (finish != OpenAI.Chat.ChatFinishReason.Stop && finish != OpenAI.Chat.ChatFinishReason.ToolCalls)
      throw new ProviderOperationException(ProviderFailure.IncompleteResponse);
    draftCapture?.ChatFinish();
    toolFinish = finish == OpenAI.Chat.ChatFinishReason.ToolCalls;
    terminal = update;
  }

  private void AcceptChatReasoning(JsonElement delta, ChatResponseUpdate update) {
    string? alternate = ReadReasoning(delta, "reasoning");
    string? standard = ReadReasoning(delta, "reasoning_content");
    string? copilot = connection.Route == ProviderRoute.GitHubCopilot ? ReadReasoning(delta, "reasoning_text") : null;
    bool hasAlternate = !string.IsNullOrEmpty(alternate);
    bool hasStandard = !string.IsNullOrEmpty(standard);
    bool hasCopilot = !string.IsNullOrEmpty(copilot);
    if (hasStandard && (hasAlternate || hasCopilot) || hasAlternate && hasCopilot)
      throw Invalid("multiple reasoning fields in one update");
    if (!hasAlternate && !hasStandard && !hasCopilot) return;
    string field = hasAlternate ? "reasoning" : "reasoning_content";
    if (hasCopilot) field = "reasoning_text";
    if (reasoningField is not null && reasoningField != field) throw Invalid("reasoning field changed during stream");
    reasoningField = field;
    // MEAI already extracts reasoning_content; compatible aliases need explicit preservation.
    if (!hasStandard) {
      if (update.Contents.Any(content => content is TextReasoningContent)) throw Invalid("duplicate reasoning content");
      update.Contents.Add(new TextReasoningContent(hasCopilot ? copilot : alternate));
    }
  }

  private static string? ReadReasoning(JsonElement delta, string field) =>
      delta.ValueKind == JsonValueKind.Object && delta.TryGetProperty(field, out var value) ? value.GetString() : null;

  internal ChatResponseUpdate Complete() {
    if (ResponseFailure is not null) throw ResponseFailure.Exception;
    if (terminal is null) throw ProviderOperationException.StreamInterrupted();
    var calls = scope.Api == LlmApi.OpenAIResponses ? ResponseCalls() : chatCalls;
    if (scope.Api == LlmApi.OpenAIChatCompletions && chatCallIndexes.Count != calls.Count)
      throw Invalid("tool call count does not match streamed indexes");
    if (scope.Api == LlmApi.OpenAIChatCompletions && toolFinish != (calls.Count > 0))
      throw Invalid("tool finish does not match tool calls");
    if (calls.Select(call => call.CallId).Distinct(StringComparer.Ordinal).Count() != calls.Count)
      throw Invalid("duplicate function call ID");
    foreach (var call in calls) ValidateCall(call);
    LlmProviderResponse response;
    if (scope.Api == LlmApi.OpenAIResponses) {
      // A completed envelope must agree with what was already shown to the caller.
      string finalText = string.Concat(output!.OfType<MessageResponseItem>()
          .SelectMany(item => item.Content).Select(part => part.Text));
      if (!text.Equals(finalText.AsSpan())) throw Invalid("final text differs from streamed text");
      response = LlmProviderContext.CaptureResponses(scope, encodedOutput!);
      if (annotations?.HasMissingAnnotation(output!) == true)
        warnings.Flag(ProviderResponseWarningLocation.ResponsesOutputTextAnnotation);
    } else {
      var message = new ChatMessage(ChatRole.Assistant, text.ToString());
      if (reasoning.Length > 0) message.Contents.Add(new TextReasoningContent(reasoning.ToString()));
      foreach (var call in calls) message.Contents.Add(call);
      response = LlmProviderContext.CaptureChat(scope, message, reasoningField ?? "reasoning_content", reasoningOpaque, chatReplay);
    }
    var final = new ChatResponseUpdate(ChatRole.Assistant, calls.Cast<AIContent>().ToList()) {
      ResponseId = terminal.ResponseId,
      MessageId = terminal.MessageId,
      ModelId = terminal.ModelId,
      CreatedAt = terminal.CreatedAt,
      FinishReason = calls.Count > 0 ? ChatFinishReason.ToolCalls : ChatFinishReason.Stop
    };
    LlmProviderContext.SetResponse(final, response);
    drafts?.Reconcile(calls);
    warnings.Attach(final);
    return final;
  }

  private List<FunctionCallContent> ResponseCalls() {
    List<FunctionCallContent> calls = [];
    foreach (var item in output!.OfType<FunctionCallResponseItem>()) {
      using var arguments = ParseArguments(item);
      if (arguments.RootElement.ValueKind != JsonValueKind.Object) {
        throw new ProviderOperationException(ProviderFailure.InvalidProviderResponse, "function call arguments are not an object") {
          ArgumentRejection = ProviderArgumentRejection.ArgumentsNotObject
        };
      }
      var values = JsonSerializer.Deserialize<Dictionary<string, object?>>(item.FunctionArguments.ToMemory().Span)!;
      calls.Add(new FunctionCallContent(item.CallId, item.FunctionName, values));
    }
    return calls;
  }

  private JsonDocument ParseArguments(FunctionCallResponseItem item) {
    try {
      return JsonDocument.Parse(item.FunctionArguments);
    } catch (JsonException) {
      // Complete's caller classifies the original parser error.
      InvalidArgumentsJson = true;
      throw;
    }
  }

  private void ValidateCall(FunctionCallContent call) {
    if (string.IsNullOrWhiteSpace(call.CallId)) throw Invalid("missing function call ID");
    if (string.IsNullOrWhiteSpace(call.Name)) throw Invalid("missing function name");
    if (!allowedFunctions.Contains(call.Name)) throw Invalid("call to undeclared tool", call.Name);
    if (call.Arguments is null) {
      var failure = Invalid("missing function call arguments");
      if (scope.Api == LlmApi.OpenAIResponses)
        failure.ArgumentRejection = ProviderArgumentRejection.MissingArguments;
      throw failure;
    }
    if (call.Exception is not null) throw Invalid("function call contains execution error");
    if (call.InformationalOnly) throw Invalid("informational function call");
  }

  private int ValidateItem(BinaryData json, int index, int previousBytes, string stage, out bool opaque) {
    using var document = JsonDocument.Parse(json.ToMemory());
    var root = document.RootElement;
    string? type = root.GetProperty("type").GetString();
    if (type is "message") {
      if (root.GetProperty("role").GetString() != "assistant") throw Invalid("message role is not assistant");
      if (root.GetProperty("content").EnumerateArray().Any(part => part.GetProperty("type").GetString() != "output_text"))
        throw Invalid("unsupported message content type");
    } else if (type is "function_call") {
      if (root.TryGetProperty("status", out var status) && status.GetString() != "completed")
        throw Invalid("function call is not completed");
      string? functionNamespace = root.TryGetProperty("namespace", out var ns) ? ns.GetString() : null;
      if (connection.Route == ProviderRoute.ChatGpt ? functionNamespace != "urd" : functionNamespace is not null)
        throw Invalid("function call namespace mismatch");
    } else if (type != "reasoning") {
      throw Invalid("unexpected output item type", type);
    }

    opaque = backgroundResult is not null && type == "reasoning" && root.TryGetProperty("encrypted_content", out var encrypted)
        && encrypted.ValueKind == JsonValueKind.String && !encrypted.ValueEquals("")
        && EmptyParts(root, "summary") && EmptyParts(root, "content");
    int bytes = json.ToMemory().Length;
    long total = (long)previousBytes + bytes;
    if (total > MaximumOutputBytes) {
      throw new ProviderOperationException(ProviderFailure.InvalidProviderResponse,
          $"Completed output exceeded {MaximumOutputBytes / (1024 * 1024)} MiB at {type} item {index} ({total} bytes total).") {
        OutputLimit = new(stage, type, index, bytes, total, MaximumOutputBytes)
      };
    }
    return (int)total;
  }

  private static bool EmptyParts(JsonElement item, string key) => !item.TryGetProperty(key, out var parts)
      || parts.ValueKind == JsonValueKind.Null || (parts.ValueKind == JsonValueKind.Array && parts.GetArrayLength() == 0);

  private void Count(string? value) => contentBytes = Add(contentBytes, Encoding.UTF8.GetByteCount(value ?? ""),
      "streamed content size limit exceeded");
  private static int Add(int total, int count, string reason) =>
      count <= MaximumOutputBytes - total ? total + count : throw Invalid(reason);
  private static ProviderOperationException Invalid(string reason, string? identifier = null) {
    if (IsSafeIdentifier(identifier)) reason += $" '{identifier}'";
    return new(ProviderFailure.InvalidProviderResponse, reason);
  }

  private static bool IsSafeIdentifier(string? value) {
    if (value is not { Length: > 0 and <= 64 }) return false;
    return value.All(character => character is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or
        '_' or '.' or ':' or '-');
  }
}

#pragma warning restore OPENAI001, MEAI001
