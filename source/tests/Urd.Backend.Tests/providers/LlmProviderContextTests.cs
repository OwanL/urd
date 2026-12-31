using System.ClientModel.Primitives;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenAI.Chat;
using OpenAI.Responses;
using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.Providers;
using Xunit;
using static Urd.Backend.Tests.Support.OpenAIStreams;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

#pragma warning disable OPENAI001 // Exercise the pinned SDK's real native persistence APIs offline.

namespace Urd.Backend.Tests.Providers;

public sealed class LlmProviderContextTests {
  private static readonly LlmProviderScope Responses = new(Guid.NewGuid(), 3, LlmApi.OpenAIResponses, "requested-model");
  private static readonly LlmProviderScope Chat = Responses with { Api = LlmApi.OpenAIChatCompletions };

  [Theory]
  [InlineData("connection")]
  [InlineData("generation")]
  [InlineData("api")]
  [InlineData("model")]
  public void ChangedScopeKeepsVisibleTextAndCallsButOmitsPrivateReasoning(string change) {
    LlmProviderResponse captured = LlmProviderContext.CaptureResponses(Responses, [
      Item("""{"type":"message","role":"assistant","content":[{"type":"output_text","text":"Visible","annotations":[]}] }"""),
      Item("""{"type":"reasoning","summary":[{"type":"summary_text","text":"Private"}],"encrypted_content":"opaque"}"""),
      Item("""{"type":"function_call","call_id":"call-1","name":"lookup","arguments":"{\"value\":1}"}""")
    ]);
    LlmProviderScope target = change switch {
      "connection" => Responses with { ConnectionId = Guid.NewGuid() },
      "generation" => Responses with { Generation = Responses.Generation + 1 },
      "api" => Chat,
      _ => Responses with { ModelId = "another-requested-model" }
    };

    ChatMessage portable = Assert.Single(LlmMessageProjection.Prepare([LlmProviderContext.Restore(Reload(captured))], target));

    Assert.Equal("Visible", portable.Text);
    Assert.Null(portable.RawRepresentation);
    Assert.DoesNotContain(portable.Contents, content => content is TextReasoningContent);
    Assert.All(portable.Contents, content => Assert.Null(content.RawRepresentation));
    FunctionCallContent call = Assert.Single(portable.Contents.OfType<FunctionCallContent>());
    Assert.Equal("call-1", call.CallId);
    Assert.Equal("lookup", call.Name);
    Assert.Equal("{\"value\":1}", JsonSerializer.Serialize(call.Arguments));
  }

  [Theory]
  [InlineData(ProviderRoute.OpenAI, LlmApi.OpenAIResponses)]
  [InlineData(ProviderRoute.ChatGpt, LlmApi.OpenAIResponses)]
  [InlineData(ProviderRoute.Custom, LlmApi.OpenAIResponses)]
  [InlineData(ProviderRoute.Custom, LlmApi.OpenAIChatCompletions)]
  public async Task ModelSwitchSendsVisibleHistoryInTheDestinationFormat(ProviderRoute route, LlmApi api) {
    LlmProviderResponse captured = LlmProviderContext.CaptureResponses(Responses, [
      Item("""{"type":"message","id":"old-message-1","role":"assistant","phase":"commentary","extra_metadata":"ignored","content":[{"type":"output_text","text":"Work","annotations":[],"extra_part_metadata":true},{"type":"output_text","text":"ing","annotations":[]}]}"""),
      Item("""{"type":"reasoning","id":"old-reasoning","summary":[{"type":"summary_text","text":"private thought"}],"encrypted_content":"private opaque"}"""),
      Item("""{"type":"function_call","id":"old-function-item","call_id":"call-1","name":"lookup","namespace":"urd","arguments":"{\"value\":1}","extra_call_metadata":true}"""),
      Item("""{"type":"message","id":"old-message-2","role":"assistant","phase":"final_answer","content":[{"type":"output_text","text":"Done","annotations":[]}]}"""),
      Item("""{"type":"message","id":"old-message-3","role":"assistant","phase":"future_phase","content":[{"type":"output_text","text":"Future","annotations":[]}]}""")
    ]);
    var state = new ProviderState(new(Responses.ConnectionId, "Fixture", route, api,
        new Uri("https://fixture.invalid/v1/"), AuthenticationMethod.None), Responses.Generation, 2, null, null, false, null);
    using var handler = new ScriptedOpenAIHandler(api == LlmApi.OpenAIResponses ? ProviderModelStreams.Responses() : ChatStream());
    using var http = new HttpClient(handler);
    await foreach (var _ in new OpenAIInferenceClient(http).GetStreamingResponseAsync(state,
        [LlmProviderContext.Restore(Reload(captured))], new ChatOptions { ModelId = "new-model" }, default)) { /* Drain the stream. */ }

    string body = Assert.Single(handler.Requests).Body;
    Assert.DoesNotContain("private thought", body);
    Assert.DoesNotContain("private opaque", body);
    Assert.DoesNotContain("old-message", body);
    Assert.DoesNotContain("old-function-item", body);
    Assert.DoesNotContain("old-reasoning", body);
    Assert.DoesNotContain("extra_metadata", body);
    using var document = JsonDocument.Parse(body);
    JsonElement input = document.RootElement.GetProperty(api == LlmApi.OpenAIResponses ? "input" : "messages");
    string wire = input.GetRawText();
    Assert.Contains("Working", wire);
    Assert.Contains("Done", wire);
    Assert.Contains("Future", wire);
    Assert.DoesNotContain("future_phase", wire);
    Assert.Contains("lookup", wire);
    Assert.Contains("call-1", wire);
    Assert.Contains("value", wire);
    if (api == LlmApi.OpenAIResponses) {
      JsonElement[] items = input.EnumerateArray().ToArray();
      Assert.Equal(4, items.Length);
      Assert.Equal("commentary", items[0].GetProperty("phase").GetString());
      Assert.Equal("function_call", items[1].GetProperty("type").GetString());
      Assert.Equal("final_answer", items[2].GetProperty("phase").GetString());
      Assert.False(items[3].TryGetProperty("phase", out _));
      if (route == ProviderRoute.ChatGpt)
        Assert.Equal("urd", items[1].GetProperty("namespace").GetString());
      else
        Assert.False(items[1].TryGetProperty("namespace", out _));
    } else {
      Assert.DoesNotContain("commentary", wire);
      Assert.DoesNotContain("final_answer", wire);
    }
  }

  [Theory]
  [InlineData("reasoning_content")]
  [InlineData("reasoning")]
  public void ChatNativeReasoningIsRetainedOnlyWithinItsScope(string field) {
    var message = new ChatMessage(ChatRole.Assistant, "answer");
    message.Contents.Add(new TextReasoningContent("private thought"));
    LlmProviderResponse captured = LlmProviderContext.CaptureChat(Chat, message, field);
    ChatMessage restored = LlmProviderContext.Restore(Reload(captured));

    ChatMessage sameScope = Assert.Single(LlmMessageProjection.Prepare([restored], Chat));
    using var wire = JsonDocument.Parse(ModelReaderWriter.Write(Assert.IsType<AssistantChatMessage>(sameScope.RawRepresentation)));
    Assert.Equal("private thought", wire.RootElement.GetProperty(field).GetString());

    ChatMessage changed = Assert.Single(LlmMessageProjection.Prepare([restored], Chat with { ModelId = "another-model" }));
    Assert.Equal("answer", changed.Text);
    Assert.Empty(changed.Contents.OfType<TextReasoningContent>());
    Assert.Null(changed.RawRepresentation);
  }

  [Fact]
  public void AdaptForModelPreservesNestedImagesWhenSupportedAndLabelsOmittedImagesOtherwise() {
    byte[] bytes = [1, 2, 3, 4];
    var call = new FunctionCallContent("call-image", "read", new Dictionary<string, object?>());
    AIContent[] nested = [new TextContent("image text"), new DataContent(bytes, "image/png")];
    var result = new FunctionResultContent("call-image", nested);
    var assistant = new ChatMessage(ChatRole.Assistant, [call]);
    var tool = new ChatMessage(ChatRole.Tool, [result]);
    ChatMessage[] history = [assistant, tool];

    IReadOnlyList<ChatMessage> imageModel = LlmMessageProjection.AdaptForModel(history, supportsImages: true);
    Assert.Same(assistant, imageModel[0]);
    Assert.Same(tool, imageModel[1]);
    Assert.Same(result, Assert.Single(imageModel[1].Contents.OfType<FunctionResultContent>()));
    Assert.Same(nested, Assert.IsType<AIContent[]>(result.Result));

    IReadOnlyList<ChatMessage> textModel = LlmMessageProjection.AdaptForModel(history, supportsImages: false);
    Assert.NotSame(tool, textModel[1]);
    FunctionResultContent filtered = Assert.Single(textModel[1].Contents.OfType<FunctionResultContent>());
    Assert.Equal("call-image", filtered.CallId);
    IReadOnlyList<AIContent> filteredContents = Assert.IsAssignableFrom<IReadOnlyList<AIContent>>(filtered.Result);
    Assert.Equal(["image text", "\n[Images omitted because the current model does not support images.]"],
        filteredContents.OfType<TextContent>().Select(content => content.Text));
    Assert.DoesNotContain(filteredContents, content => content is DataContent);
    Assert.Same(nested, Assert.IsType<AIContent[]>(result.Result));
    Assert.Equal("call-image", Assert.Single(textModel[0].Contents.OfType<FunctionCallContent>()).CallId);
  }

  [Theory]
  [InlineData("signature", true)]
  [InlineData("details", true)]
  [InlineData("conflict", false)]
  [InlineData("oversize", false)]
  [InlineData("fragment", false)]
  [InlineData("unknown", false)]
  [InlineData("unkeyed", false)]
  [InlineData("other-host", false)]
  public async Task CompatibleChatExtensionsStayWithTheirCallAndGrant(string scenario, bool retained) {
    bool router = scenario is "details" or "fragment" or "unknown";
    string endpoint = router ? "https://openrouter.ai/api/v1/" : "https://generativelanguage.googleapis.com/v1beta/openai/";
    if (scenario == "other-host") endpoint = "https://fixture.invalid/v1/";
    bool keyed = scenario != "unkeyed";
    var state = new ProviderState(new(Chat.ConnectionId, "Fixture", ProviderRoute.Custom, Chat.Api,
        new Uri(endpoint), keyed ? AuthenticationMethod.ApiKey : AuthenticationMethod.None), Chat.Generation, 2,
        null, keyed ? new("synthetic-key", null, null, null, null, []) : null, false, null);
    static string Chunk(object call) => ProviderModelStreams.ChatChunk(new { tool_calls = new[] { call } });
    var function = new { name = "lookup", arguments = "{}" };
    string wire = Chunk(new { index = 1, id = "second", type = "function", function }) +
        Chunk(new { index = 0, id = "first", type = "function", function });
    if (scenario == "signature") {
      wire += ProviderModelStreams.ChatChunk(new {
        tool_calls = Enumerable.Range(2, LlmToolCall.MaxPerResponse - 2)
            .Select(index => new { index, id = $"call-{index}", type = "function", function })
      });
    }
    if (router) {
      string Detail(int index, string data) => ProviderModelStreams.ChatChunk(new {
        reasoning_details = new[] { new { index, type = "reasoning.encrypted", format = "unknown", data } }
      });
      wire += Detail(0, "private-marker");
      if (scenario == "fragment") wire += Detail(0, "fragment");
      if (scenario == "unknown") wire += Detail(1, "ignored").Replace("\"data\"", "\"other\"");
    } else {
      string Signature(string value) => Chunk(new { index = 0, extra_content = new { google = new { thought_signature = value } } });
      wire += Signature(scenario == "oversize" ? "private-marker" + new string('x', 65_536) : "private-marker");
      if (scenario == "conflict") wire += Signature("another");
    }
    wire += ProviderModelStreams.ChatChunk(new { }, "tool_calls") + "data: [DONE]\n\n";
    using var handler = new ScriptedOpenAIHandler(wire);
    using var http = new HttpClient(handler);
    var options = new ChatOptions { ModelId = Chat.ModelId, Tools = [AIFunctionFactory.Create(() => "ok", name: "lookup")] };
    ChatResponseUpdate? final = null;
    await foreach (var update in new OpenAIInferenceClient(http).GetStreamingResponseAsync(state,
        [new ChatMessage(ChatRole.User, "go")], options, default)) final = update;
    Assert.NotNull(final);
    Assert.Equal(retained, ProviderResponseWarning.GetWarning(final) is null);
    var captured = Assert.IsType<LlmProviderResponse>(LlmProviderContext.GetResponse(final));
    var restored = LlmProviderContext.Restore(Reload(captured));
    var history = new List<ChatMessage> { restored };
    foreach (var call in restored.Contents.OfType<FunctionCallContent>())
      history.Add(new(ChatRole.Tool, [new FunctionResultContent(call.CallId, "result_" + call.CallId)]));
    using var followUp = new ScriptedOpenAIHandler(ChatStream());
    using var next = new HttpClient(followUp);
    foreach (var target in new[] { state, state with { Generation = state.Generation + 1 } }) {
      await new OpenAIInferenceClient(next).GetStreamingResponseAsync(target, history, options, default).LastAsync();
      string body = followUp.Requests[^1].Body;
      Assert.Contains("result_first", body);
      Assert.Contains("result_second", body);
      Assert.Equal(retained && target == state, body.Contains("private-marker", StringComparison.Ordinal));
    }
    using var request = JsonDocument.Parse(followUp.Requests[0].Body);
    var message = request.RootElement.GetProperty("messages")[0];
    var calls = message.GetProperty("tool_calls").EnumerateArray().ToDictionary(call => call.GetProperty("id").GetString()!);
    Assert.False(calls["second"].TryGetProperty("extra_content", out _));
    Assert.Equal(retained && !router, calls["first"].TryGetProperty("extra_content", out _));
    Assert.Equal(retained && router, message.TryGetProperty("reasoning_details", out _));
  }

  private static BinaryData Item(string json) => ModelReaderWriter.Write(ModelReaderWriter.Read<ResponseItem>(BinaryData.FromString(json))!);

  private static LlmProviderResponse Reload(LlmProviderResponse response) =>
      JsonSerializer.Deserialize<LlmProviderResponse>(JsonSerializer.Serialize(response))!;
}

#pragma warning restore OPENAI001
