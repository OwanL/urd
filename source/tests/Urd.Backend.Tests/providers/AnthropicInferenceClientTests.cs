using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.Providers;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.Usage;
using Xunit;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Providers;

public sealed class AnthropicInferenceClientTests {
  private const string Model = "claude-fixture";
  private const string Bearer = "synthetic-copilot-bearer";
  private static readonly byte[] png = [1, 2, 3];
  private static readonly TimeSpan probeTimeout = TimeSpan.FromMilliseconds(500);
  private static readonly string messageStart = Event("message_start", """
      {"message":{"type":"message","id":"msg_round","model":"resolved-alias","role":"assistant","content":[],"stop_reason":null,
        "usage":{"input_tokens":14,"cache_read_input_tokens":3,"cache_creation_input_tokens":0,"output_tokens":1}}}
      """);
  private static readonly string textBlock = Event("content_block_start", """{"index":0,"content_block":{"type":"text","text":""}}""") +
      Event("content_block_delta", """{"index":0,"delta":{"type":"text_delta","text":"Found it."}}""") + BlockStop(0);
  private static readonly string thinkingBlocks = Event("content_block_start", """{"index":0,"content_block":{"type":"thinking","thinking":"","signature":""}}""") +
      Event("content_block_delta", """{"index":0,"delta":{"type":"thinking_delta","thinking":"private reasoning"}}""") +
      Event("content_block_delta", """{"index":0,"delta":{"type":"signature_delta","signature":"signed-for-original-scope"}}""") + BlockStop(0) +
      Event("content_block_start", """{"index":1,"content_block":{"type":"redacted_thinking","data":"opaque-reasoning"}}""") + BlockStop(1);
  private static readonly string messageStop = Event("message_stop", "{}");

  [Fact]
  public async Task RetainsSixteenMiBBlockWithSeparateEventAndStorageFraming() {
    const string emptyBlock = """{"type":"text","text":""}""";
    string text = new('x', 16 * 1024 * 1024 - emptyBlock.Length);
    string events = messageStart + textBlock.Replace("Found it.", text, StringComparison.Ordinal) + End();
    var updates = await ReadStreamAsync(events);
    var response = Assert.IsType<LlmProviderResponse>(LlmProviderContext.GetResponse(updates[^1]));
    Assert.Equal(text, LlmProviderContext.Replay(response).Text);
  }

  [Fact]
  public async Task RejectsContentAboveSixteenMiBEvenWhenItFitsTheEvent() {
    string text = new('x', 16 * 1024 * 1024);
    string events = messageStart + textBlock.Replace("Found it.", text, StringComparison.Ordinal) + End();
    var error = await Assert.ThrowsAsync<ProviderOperationException>(() => ReadStreamAsync(events));
    Assert.Equal(ProviderFailure.InvalidProviderResponse, error.Failure);
    Assert.Equal("Anthropic content exceeds the retained context limit", error.Reason);
  }

  [Fact]
  public async Task NonEmptyInitialToolInputAppearsInTheProvisionalDraftPreview() {
    using var handler = new FakeHandler(Replies(
        new FixtureStream(messageStart + InitialToolBlock() + End("tool_use"))));
    using var transport = new HttpClient(handler);
    var client = new AnthropicInferenceClient(transport);
    var previews = new List<ToolDraftUpdate>();
    using var drafts = new ToolDraftBuffer(Guid.NewGuid(), Guid.NewGuid(), new Lock(),
        (draft, readLatest) => previews.Add(readLatest?.Invoke() ?? draft));
    ChatOptions options = Options();
    options.Tools!.Insert(0, AIFunctionFactory.Create(() => "pong", "ping"));
    options.AdditionalProperties = new() { [ToolDraftBuffer.PropertyName] = drafts };

    await CollectAsync(client, State(), History(), options);

    Assert.Contains(previews, preview => preview.State == "drafting" && preview.Head.Contains("initial", StringComparison.Ordinal));
    Assert.Contains("initial", Assert.Single(previews, preview => preview.State == "drafted").Head, StringComparison.Ordinal);
  }

  [Fact]
  public async Task ToolRoundTripReplaysNativeThinkingOnlyInItsOriginalScope() {
    using var handler = new FakeHandler(Replies(
        new FixtureStream(messageStart + thinkingBlocks + ToolBlock(2) + End("tool_use")),
        new FixtureStream(messageStart + textBlock + End()), new FixtureStream(messageStart + textBlock + End())));
    using var transport = new HttpClient(handler);
    var client = new AnthropicInferenceClient(transport);
    ProviderState state = State(maxOutputTokens: 7200);
    ChatOptions options = Options();
    options.Instructions = "top-level instruction";
    options.Tools!.Insert(0, AIFunctionFactory.Create(() => "pong", "ping"));
    options.AdditionalProperties = new() { [OpenAIInferenceClient.SessionIdProperty] = Guid.NewGuid() };
    ChatMessage[] input = [new(ChatRole.System, "system input"), new(ChatRole.User, [
      new TextContent("look it up"), new DataContent(png, "image/png")
    ])];

    List<ChatResponseUpdate> first = await CollectAsync(client, state, input, options);
    Assert.Equal("private reasoning", Assert.Single(first.SelectMany(update => update.Contents).OfType<TextReasoningContent>()).Text);
    var final = Assert.Single(first, update => update.FinishReason is not null);
    Assert.Same(first[^1], final);
    Assert.Equal(ChatFinishReason.ToolCalls, final.FinishReason);
    FunctionCallContent call = Assert.IsType<FunctionCallContent>(Assert.Single(final.Contents));
    Assert.Equal("toolu_lookup", call.CallId);
    Assert.Equal("lookup", call.Name);
    Assert.Equal("key", Assert.IsType<JsonElement>(call.Arguments!["key"]).GetString());
    Assert.DoesNotContain(first[..^1], update => update.Contents.Any(part => part is FunctionCallContent));

    UsageDetails usage = AddUsage(first);
    Assert.Equal(17, usage.InputTokenCount);
    Assert.Equal(3, usage.CachedInputTokenCount);
    Assert.Equal(7, usage.OutputTokenCount);
    Assert.Equal(24, usage.TotalTokenCount);
    Assert.Equal(0, usage.AdditionalCounts!["cache_write_30m_tokens"]);

    var native = LlmProviderContext.GetResponse(final)!;
    Assert.Equal(Model, native.Scope.ModelId);
    ChatMessage assistant = LlmProviderContext.Restore(native);
    var result = new FunctionResultContent(call.CallId, new AIContent[] {
      new TextContent("tool output"), new DataContent(png, "image/png")
    }) { Exception = new InvalidOperationException("test-only detail") };
    ChatMessage[] continued = [.. input, assistant, new(ChatRole.Tool, [result])];
    List<ChatResponseUpdate> second = await CollectAsync(client, state, continued, options);
    Assert.Equal("Found it.", Assert.Single(second.SelectMany(update => update.Contents).OfType<TextContent>()).Text);
    Assert.Equal(ChatFinishReason.Stop, second[^1].FinishReason);
    await CollectAsync(client, state with { Generation = state.Generation + 1 }, continued, options);

    Assert.Equal(3, handler.Requests.Count);
    var firstRequest = handler.Requests[0];
    Assert.Equal("https://copilot.example.test/v1/messages", firstRequest.Endpoint);
    Assert.Equal($"Bearer {Bearer}", firstRequest.Authorization);
    Assert.Equal("2023-06-01", firstRequest.AnthropicVersion);
    Assert.Equal("true", firstRequest.VisionRequest);
    Assert.Equal("user", firstRequest.Initiator);
    using var firstBody = JsonDocument.Parse(firstRequest.Body);
    JsonElement root = firstBody.RootElement;
    Assert.Equal(Model, root.GetProperty("model").GetString());
    Assert.Equal(7200, root.GetProperty("max_tokens").GetInt32());
    Assert.True(root.GetProperty("stream").GetBoolean());
    Assert.False(root.TryGetProperty("thinking", out _));
    Assert.False(root.TryGetProperty(OpenAIInferenceClient.SessionIdProperty, out _));
    Assert.Equal(["top-level instruction", "system input"], root.GetProperty("system").EnumerateArray()
        .Select(block => block.GetProperty("text").GetString()));
    JsonElement system = root.GetProperty("system");
    Assert.False(system[0].TryGetProperty("cache_control", out _));
    AssertEphemeralBreakpoint(system[1]);
    JsonElement tools = root.GetProperty("tools");
    Assert.Equal(["ping", "lookup"], tools.EnumerateArray().Select(tool => tool.GetProperty("name").GetString()));
    Assert.False(tools[0].TryGetProperty("cache_control", out _));
    AssertEphemeralBreakpoint(tools[1]);
    JsonElement userContent = root.GetProperty("messages")[0].GetProperty("content");
    Assert.Equal("AQID", userContent[1].GetProperty("source").GetProperty("data").GetString());
    Assert.False(userContent[0].TryGetProperty("cache_control", out _));
    AssertEphemeralBreakpoint(userContent[1]);
    Assert.False(root.TryGetProperty("cache_control", out _));

    Assert.Equal("agent", handler.Requests[1].Initiator);
    using var replay = JsonDocument.Parse(handler.Requests[1].Body);
    JsonElement replayMessages = replay.RootElement.GetProperty("messages");
    JsonElement nativeBlocks = replayMessages[1].GetProperty("content");
    Assert.Equal(["thinking", "redacted_thinking", "tool_use"], nativeBlocks.EnumerateArray()
        .Select(block => block.GetProperty("type").GetString()));
    using var saved = JsonDocument.Parse(native.Json);
    Assert.Equal(saved.RootElement.GetProperty("blocks").GetRawText(), nativeBlocks.GetRawText());
    Assert.Equal("signed-for-original-scope", nativeBlocks[0].GetProperty("signature").GetString());
    Assert.Equal("opaque-reasoning", nativeBlocks[1].GetProperty("data").GetString());
    Assert.All(nativeBlocks.EnumerateArray(), block => Assert.False(block.TryGetProperty("cache_control", out _)));
    Assert.Equal(system.GetRawText(), replay.RootElement.GetProperty("system").GetRawText());
    Assert.Equal(tools.GetRawText(), replay.RootElement.GetProperty("tools").GetRawText());
    Assert.Equal(userContent.GetRawText(), replayMessages[0].GetProperty("content").GetRawText());
    Assert.Equal("user", replayMessages[2].GetProperty("role").GetString());
    JsonElement resultBlock = Assert.Single(replayMessages[2].GetProperty("content").EnumerateArray());
    Assert.Equal("tool_result", resultBlock.GetProperty("type").GetString());
    Assert.Equal(call.CallId, resultBlock.GetProperty("tool_use_id").GetString());
    Assert.True(resultBlock.GetProperty("is_error").GetBoolean());
    AssertEphemeralBreakpoint(resultBlock);
    Assert.Equal("image/png", resultBlock.GetProperty("content")[1].GetProperty("source").GetProperty("media_type").GetString());
    Assert.All(resultBlock.GetProperty("content").EnumerateArray(),
        block => Assert.False(block.TryGetProperty("cache_control", out _)));
    Assert.DoesNotContain("test-only detail", handler.Requests[1].Body, StringComparison.Ordinal);
    using var switched = JsonDocument.Parse(handler.Requests[2].Body);
    JsonElement portable = Assert.Single(switched.RootElement.GetProperty("messages")[1].GetProperty("content").EnumerateArray());
    Assert.Equal("tool_use", portable.GetProperty("type").GetString());
    Assert.Equal(call.CallId, portable.GetProperty("id").GetString());
    Assert.DoesNotContain("private reasoning", handler.Requests[2].Body, StringComparison.Ordinal);
    Assert.DoesNotContain("signed-for-original-scope", handler.Requests[2].Body, StringComparison.Ordinal);
    Assert.DoesNotContain("opaque-reasoning", handler.Requests[2].Body, StringComparison.Ordinal);
  }

  [Theory]
  [InlineData("\"cache_creation_input_tokens\":8", 8L, 0L, 25L, false)]
  [InlineData("\"cache_creation_input_tokens\":8,\"cache_creation\":{\"ephemeral_5m_input_tokens\":3,\"ephemeral_1h_input_tokens\":5}", 3L, 5L, 25L, false)]
  [InlineData("\"cache_creation_input_tokens\":0", 0L, 0L, 17L, false)]
  [InlineData("\"cache_creation_input_tokens\":8,\"cache_creation\":{\"ephemeral_5m_input_tokens\":2,\"ephemeral_1h_input_tokens\":5}", null, null, 25L, true)]
  [InlineData("\"cache_creation_input_tokens\":8,\"cache_creation\":{\"ephemeral_5m_input_tokens\":8}", null, null, 25L, true)]
  [InlineData("\"cache_creation_input_tokens\":8,\"cache_creation\":\"bad\"", null, null, 25L, true)]
  [InlineData("\"cache_creation_input_tokens\":\"bad\"", null, null, null, true)]
  [InlineData("\"cache_creation\":{\"ephemeral_5m_input_tokens\":3,\"ephemeral_1h_input_tokens\":5}", 3L, 5L, 25L, false)]
  [InlineData("\"cache_creation\":{\"ephemeral_5m_input_tokens\":3}", null, null, null, true)]
  [InlineData("\"unrelated\":0", null, null, null, false)]
  public async Task NormalizesCacheCreationUsage(string fields, long? fiveMinutes, long? oneHour, long? input, bool invalid) {
    string start = Event("message_start", $$"""
        {"message":{"type":"message","id":"msg_usage","model":"resolved-alias","role":"assistant","content":[],"stop_reason":null,
          "usage":{"input_tokens":14,"cache_read_input_tokens":3,"output_tokens":1,{{fields}} } } }
        """);
    UsageDetails usage = AddUsage(await ReadStreamAsync(start + textBlock + End()));

    Assert.Equal(input, usage.InputTokenCount);
    Assert.Equal(3, usage.CachedInputTokenCount);
    Assert.Equal(fiveMinutes, Count("cache_write_5m_tokens"));
    Assert.Equal(oneHour, Count("cache_write_1h_tokens"));
    Assert.Equal(fiveMinutes is null ? null : 0L, Count("cache_write_30m_tokens"));
    Assert.Equal(fiveMinutes is null ? null : 0L, Count("cache_write_12h_tokens"));
    Assert.Equal(invalid ? 1L : null, Count(ProviderTokenUsage.InvalidCacheWrites));
    Assert.Equal(invalid ? 1L : null, Count("unsupported_pricing_tokens"));

    long? Count(string key) => usage.AdditionalCounts is { } counts && counts.TryGetValue(key, out long value) ? value : null;
  }

  [Theory]
  [InlineData("{\"ephemeral_5m_input_tokens\":8,\"ephemeral_1h_input_tokens\":0}", false)]
  [InlineData("{\"ephemeral_5m_input_tokens\":3,\"ephemeral_1h_input_tokens\":5}", true)]
  public async Task LaterBreakdownCannotContradictAnEarlierAggregate(string breakdown, bool invalid) {
    string start = Event("message_start", """
        {"message":{"type":"message","id":"msg_usage","model":"resolved-alias","role":"assistant","content":[],"stop_reason":null,
          "usage":{"input_tokens":14,"cache_read_input_tokens":3,"cache_creation_input_tokens":8,"output_tokens":1}}}
        """);
    string delta = Event("message_delta", $$"""
        {"delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":7,"cache_creation_input_tokens":8,"cache_creation":{{breakdown}} } }
        """);
    UsageDetails usage = AddUsage(await ReadStreamAsync(start + textBlock + delta + messageStop));

    Assert.Equal(25, usage.InputTokenCount);
    Assert.Equal(3, usage.CachedInputTokenCount);
    Assert.Equal(8, usage.AdditionalCounts!["cache_write_5m_tokens"]);
    Assert.Equal(invalid, usage.AdditionalCounts.ContainsKey(ProviderTokenUsage.InvalidCacheWrites));
  }

  [Fact]
  public async Task AggregateOnlyDeltaKeepsThePreviouslyReportedWriteSplit() {
    string start = Event("message_start", """
        {"message":{"type":"message","id":"msg_usage","model":"resolved-alias","role":"assistant","content":[],"stop_reason":null,
          "usage":{"input_tokens":14,"cache_read_input_tokens":3,"cache_creation_input_tokens":8,"output_tokens":1,
          "cache_creation":{"ephemeral_5m_input_tokens":3,"ephemeral_1h_input_tokens":5}}}}
        """);
    string delta = Event("message_delta", """
        {"delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":7,"cache_creation_input_tokens":9}}
        """);
    UsageDetails usage = AddUsage(await ReadStreamAsync(start + textBlock + delta + messageStop));

    Assert.Equal(26, usage.InputTokenCount);
    Assert.Equal(4, usage.AdditionalCounts!["cache_write_5m_tokens"]);
    Assert.Equal(5, usage.AdditionalCounts["cache_write_1h_tokens"]);
    Assert.False(usage.AdditionalCounts.ContainsKey(ProviderTokenUsage.InvalidCacheWrites));
  }

  [Theory]
  [InlineData(true, true, false)]
  [InlineData(true, false, true)]
  [InlineData(true, false, false)]
  [InlineData(false, true, true)]
  public async Task CacheBreakpointsOnlyMarkAvailableConversationPrefixes(bool conversation, bool system, bool tools) {
    using var handler = new FakeHandler(Replies(new FixtureStream(messageStart + textBlock + End())));
    using var transport = new HttpClient(handler);
    ChatOptions options = Options();
    if (conversation)
      options.AdditionalProperties = new() { [OpenAIInferenceClient.SessionIdProperty] = Guid.NewGuid() };
    if (system) options.Instructions = "stable instruction";
    if (!tools) options.ToolMode = ChatToolMode.None;

    await CollectAsync(new(transport), State(), History(), options);

    using var body = JsonDocument.Parse(Assert.Single(handler.Requests).Body);
    JsonElement root = body.RootElement;
    Assert.Equal(system, root.TryGetProperty("system", out var systemBlocks));
    Assert.Equal(tools, root.TryGetProperty("tools", out var toolBlocks));
    if (conversation && system) AssertEphemeralBreakpoint(Assert.Single(systemBlocks.EnumerateArray()));
    if (conversation && tools) AssertEphemeralBreakpoint(Assert.Single(toolBlocks.EnumerateArray()));
    JsonElement userBlock = Assert.Single(root.GetProperty("messages")[0].GetProperty("content").EnumerateArray());
    if (conversation) AssertEphemeralBreakpoint(userBlock);
    else Assert.DoesNotContain("cache_control", root.GetRawText(), StringComparison.Ordinal);
  }

  [Fact]
  public async Task ConversationBreakpointMovesAcrossGrowingHistory() {
    using var handler = new FakeHandler(Replies(
        new FixtureStream(messageStart + textBlock + End()),
        new FixtureStream(messageStart + textBlock + End()),
        new FixtureStream(messageStart + textBlock + End())));
    using var transport = new HttpClient(handler);
    var client = new AnthropicInferenceClient(transport);
    ProviderState state = State();
    ChatOptions options = Options();
    options.Instructions = "stable instruction";
    options.AdditionalProperties = new() { [OpenAIInferenceClient.SessionIdProperty] = Guid.NewGuid() };
    ChatMessage[] first = [new(ChatRole.User, "first question")];
    // The first write falls outside the newest breakpoint's 20-block lookback.
    ChatMessage[] second = [.. first, new(ChatRole.Assistant, "first answer"),
      new(ChatRole.User, Enumerable.Range(0, 20).Select(i => (AIContent)new TextContent($"part {i}")).ToArray()),
      new(ChatRole.User, [new DataContent(png, "image/png")])];
    ChatMessage[] third = [.. second, new(ChatRole.Assistant, "second answer"),
      new(ChatRole.User, "third question"), new(ChatRole.User, "")];

    await CollectAsync(client, state, first, options);
    await CollectAsync(client, state, second, options);
    await CollectAsync(client, state, third, options);

    using var firstBody = JsonDocument.Parse(handler.Requests[0].Body);
    using var secondBody = JsonDocument.Parse(handler.Requests[1].Body);
    using var thirdBody = JsonDocument.Parse(handler.Requests[2].Body);
    JsonElement firstRoot = firstBody.RootElement;
    JsonElement secondRoot = secondBody.RootElement;
    JsonElement thirdRoot = thirdBody.RootElement;
    foreach (string property in new[] { "system", "tools" }) {
      JsonElement stable = firstRoot.GetProperty(property);
      AssertEphemeralBreakpoint(Assert.Single(stable.EnumerateArray()));
      Assert.Equal(stable.GetRawText(), secondRoot.GetProperty(property).GetRawText());
      Assert.Equal(stable.GetRawText(), thirdRoot.GetProperty(property).GetRawText());
    }
    JsonElement firstMessages = firstRoot.GetProperty("messages");
    JsonElement secondMessages = secondRoot.GetProperty("messages");
    JsonElement thirdMessages = thirdRoot.GetProperty("messages");
    JsonElement firstBlock = firstMessages[0].GetProperty("content")[0];
    Assert.Equal("text", firstBlock.GetProperty("type").GetString());
    AssertEphemeralBreakpoint(firstBlock);
    Assert.Equal(firstMessages[0].GetRawText(), secondMessages[0].GetRawText());
    Assert.Equal(WithoutBreakpoint(firstBlock), thirdMessages[0].GetProperty("content")[0].GetRawText());
    Assert.Equal(secondMessages[1].GetRawText(), thirdMessages[1].GetRawText());
    Assert.False(secondMessages[1].GetProperty("content")[0].TryGetProperty("cache_control", out _));
    JsonElement secondContent = secondMessages[2].GetProperty("content");
    Assert.Equal(21, secondContent.GetArrayLength());
    Assert.All(secondContent.EnumerateArray().Take(20), block => Assert.False(block.TryGetProperty("cache_control", out _)));
    Assert.Equal("image", secondContent[20].GetProperty("type").GetString());
    AssertEphemeralBreakpoint(secondContent[20]);
    Assert.Equal(secondMessages[2].GetRawText(), thirdMessages[2].GetRawText());
    Assert.False(thirdMessages[3].GetProperty("content")[0].TryGetProperty("cache_control", out _));
    JsonElement lastBlock = Assert.Single(thirdMessages[4].GetProperty("content").EnumerateArray());
    Assert.Equal("text", lastBlock.GetProperty("type").GetString());
    AssertEphemeralBreakpoint(lastBlock);
  }

  public static IEnumerable<object[]> DiscardedFieldFixtures() {
    yield return ["text block", "{\"type\":\"text\",\"text\":\"initial\",\"future\":{\"detail\":\"lost\"}}", "", "end_turn"];
    yield return ["thinking block", "{\"type\":\"thinking\",\"thinking\":\"thought\",\"signature\":\"signed\",\"future\":true}", "", "end_turn"];
    yield return ["redacted block", "{\"type\":\"redacted_thinking\",\"data\":\"opaque\",\"future\":1}", "", "end_turn"];
    yield return ["tool block", "{\"type\":\"tool_use\",\"id\":\"call\",\"name\":\"lookup\",\"input\":{},\"future\":\"lost\"}", "", "tool_use"];
    yield return ["text delta", "{\"type\":\"text\",\"text\":\"\"}", "{\"type\":\"text_delta\",\"text\":\"hello\",\"future\":[1]}", "end_turn"];
    yield return ["thinking delta", "{\"type\":\"thinking\",\"thinking\":\"\",\"signature\":\"signed\"}", "{\"type\":\"signature_delta\",\"signature\":\"-more\",\"future\":\"lost\"}", "end_turn"];
    yield return ["tool delta", "{\"type\":\"tool_use\",\"id\":\"call\",\"name\":\"lookup\",\"input\":{}}", "{\"type\":\"input_json_delta\",\"partial_json\":\"{}\",\"future\":\"lost\"}", "tool_use"];
    yield return ["thinking content delta", "{\"type\":\"thinking\",\"thinking\":\"\",\"signature\":\"\"}", "{\"type\":\"thinking_delta\",\"thinking\":\"thought\",\"future\":\"lost\"}", "end_turn"];
  }

  [Theory]
  [MemberData(nameof(DiscardedFieldFixtures))]
  public async Task DiscardedDirectFieldsWarnOnlyOnSuccessfulFinalUpdate(string _, string block, string delta, string reason) {
    string events = WarningBlock(block, delta);
    // A thinking delta needs a signature before the block can complete.
    if (delta.Contains("thinking_delta", StringComparison.Ordinal))
      events = events.Replace(BlockStop(0), Event("content_block_delta", """{"index":0,"delta":{"type":"signature_delta","signature":"signed"}}""") + BlockStop(0), StringComparison.Ordinal);
    using var stream = new FixtureStream(messageStart + events + End(reason));
    using var handler = new FakeHandler(Replies(stream));
    using var transport = new HttpClient(handler);

    List<ChatResponseUpdate> updates = await CollectAsync(new(transport), State(), History(), Options());

    Assert.All(updates[..^1], update => Assert.Null(ProviderResponseWarning.GetWarning(update)));
    ChatResponseUpdate final = updates[^1];
    Assert.Equal(new ProviderResponseWarning(LlmApi.AnthropicMessages, delta.Length == 0
        ? ProviderResponseWarningLocation.AnthropicContentBlock : ProviderResponseWarningLocation.AnthropicContentBlockDelta),
        ProviderResponseWarning.GetWarning(final));
    Assert.Equal(reason == "tool_use" ? ChatFinishReason.ToolCalls : ChatFinishReason.Stop, final.FinishReason);
    Assert.Equal("msg_round", final.ResponseId);
    Assert.Equal("msg_round", final.MessageId);
    Assert.Equal("resolved-alias", final.ModelId);
    Assert.NotNull(LlmProviderContext.GetResponse(final));
    Assert.Equal(17, AddUsage(updates).InputTokenCount);
    Assert.Equal(7, AddUsage(updates).OutputTokenCount);
    if (reason == "tool_use") Assert.IsType<FunctionCallContent>(Assert.Single(final.Contents));
    Assert.True(stream.Disposed);
  }

  [Fact]
  public async Task RepeatedDiscardedDataOnlyReportsFirstLocation() {
    const string block = """{"type":"text","text":"","future":"lost"}""";
    const string delta = """{"type":"text_delta","text":"hello","future":true}""";
    List<ChatResponseUpdate> updates = await ReadStreamAsync(messageStart + WarningBlock(block, delta) + End());

    Assert.All(updates[..^1], update => Assert.Null(ProviderResponseWarning.GetWarning(update)));
    Assert.Equal(new ProviderResponseWarning(LlmApi.AnthropicMessages, ProviderResponseWarningLocation.AnthropicContentBlock),
        ProviderResponseWarning.GetWarning(updates[^1]));
  }

  [Theory]
  [InlineData("null")]
  [InlineData("\"\"")]
  [InlineData("[]")]
  [InlineData("{}")]
  public async Task EmptyDiscardedFieldsDoNotWarn(string empty) {
    string block = $$"""{"type":"text","text":"","future":{{empty}}}""";
    string delta = $$"""{"type":"text_delta","text":"hello","future":{{empty}}}""";
    List<ChatResponseUpdate> updates = await ReadStreamAsync(messageStart + WarningBlock(block, delta) + End());

    Assert.All(updates, update => Assert.Null(ProviderResponseWarning.GetWarning(update)));
    Assert.Equal(ChatFinishReason.Stop, updates[^1].FinishReason);
  }

  [Theory]
  [InlineData("null")]
  [InlineData("[]")]
  public async Task AbsentCitationsDoNotWarn(string citations) {
    string block = $$"""{"type":"text","text":"hello","citations":{{citations}}}""";
    List<ChatResponseUpdate> updates = await ReadStreamAsync(messageStart + WarningBlock(block, "") + End());

    Assert.All(updates, update => Assert.Null(ProviderResponseWarning.GetWarning(update)));
    Assert.Equal(ChatFinishReason.Stop, updates[^1].FinishReason);
  }

  [Fact]
  public async Task ValidAbsentAndNestedToolFieldsDoNotWarn() {
    string block = """{"type":"tool_use","id":"call","name":"lookup","caller":{"type":"direct"},"input":{"future":{"detail":"retained"}}}""";
    List<ChatResponseUpdate> updates = await ReadStreamAsync(messageStart + WarningBlock(block, "") + End("tool_use"));

    Assert.All(updates, update => Assert.Null(ProviderResponseWarning.GetWarning(update)));
    var call = Assert.IsType<FunctionCallContent>(Assert.Single(updates[^1].Contents));
    Assert.Equal("retained", Assert.IsType<JsonElement>(call.Arguments!["future"]).GetProperty("detail").GetString());
    Assert.NotNull(LlmProviderContext.GetResponse(updates[^1]));
  }

  [Theory]
  [InlineData("missing-stop")]
  [InlineData("late-error")]
  [InlineData("dispose-error")]
  [InlineData("invalid-citations")]
  [InlineData("invalid-caller")]
  [InlineData("mismatched-delta")]
  public async Task FailedExchangesNeverPublishPendingWarnings(string variant) {
    string block = variant switch {
      "invalid-citations" => """{"type":"text","text":"hello","future":"lost","citations":[{}]}""",
      "invalid-caller" => """{"type":"tool_use","id":"call","name":"lookup","input":{},"future":"lost","caller":{"type":"server_tool_use"}}""",
      _ => """{"type":"text","text":"hello","future":"lost"}"""
    };
    string ending = variant switch {
      "missing-stop" => Delta("end_turn"),
      "late-error" => End() + Event("error", """{"error":{"type":"overloaded_error","message":"busy"}}"""),
      _ => End()
    };
    string delta = variant == "mismatched-delta" ? """{"type":"thinking_delta","thinking":"wrong"}""" : "";
    using var stream = new FixtureStream(messageStart + WarningBlock(block, delta) + ending, failDisposal: variant == "dispose-error");
    using var handler = new FakeHandler(Replies(stream));
    using var transport = new HttpClient(handler);
    var observed = new List<ChatResponseUpdate>();

    var error = await Assert.ThrowsAsync<ProviderOperationException>(() => CollectAsync(new(transport), State(), History(), Options(), observed));

    if (variant is "invalid-citations" or "invalid-caller" or "mismatched-delta")
      Assert.Equal(ProviderFailure.InvalidProviderResponse, error.Failure);
    Assert.All(observed, update => {
      Assert.Null(ProviderResponseWarning.GetWarning(update));
      Assert.Null(update.FinishReason);
      Assert.Null(LlmProviderContext.GetResponse(update));
    });
    Assert.True(stream.Disposed);
  }

  [Theory]
  [InlineData("complete", 25L, false)]
  [InlineData("max-tokens", 25L, false)]
  [InlineData("same-output", 1L, false)]
  [InlineData("no-final-output", null, true)]
  [InlineData("interrupted", null, true)]
  [InlineData("cancelled", null, true)]
  public async Task LedgerDistinguishesOpeningAndFinalOutputUsage(string variant, long? finalOutput, bool estimated) {
    const string model = "claude-sonnet-4.6";
    string start = messageStart.Replace("resolved-alias", model, StringComparison.Ordinal);
    string text = Event("content_block_start", """{"index":0,"content_block":{"type":"text","text":""}}""") +
        Event("content_block_delta", """{"index":0,"delta":{"type":"text_delta","text":"This is plainly more than one token of actual output, even before final usage is known."}}""") + BlockStop(0);
    string ending = variant switch {
      "complete" or "max-tokens" or "same-output" => Event("message_delta", JsonSerializer.Serialize(new {
        delta = new { stop_reason = variant == "max-tokens" ? "max_tokens" : "end_turn" },
        usage = new { output_tokens = finalOutput }
      })) + messageStop,
      "no-final-output" => Event("message_delta", """{"delta":{"stop_reason":"end_turn"},"usage":{}}""") + messageStop,
      _ => ""
    };
    using var database = new TemporaryDatabase();
    using var store = TestStore.Open(database);
    using var wire = new FixtureStream(start + text + ending, holdEof: variant == "cancelled");
    using var handler = new FakeHandler(Replies(wire));
    using var transport = new HttpClient(handler);
    var adapter = new AnthropicInferenceClient(transport);
    ProviderState state = State();
    ChatMessage[] input = History();
    ChatOptions options = new() { ModelId = model };
    Guid session = Guid.NewGuid();
    var stream = UsageStream.Observe(ct => adapter.GetStreamingResponseAsync(state, input, options, ct).GetAsyncEnumerator(ct),
        store.Usage, state.Connection, input, options, new(session, null, "conversation"));
    var observed = new List<ChatResponseUpdate>();
    using var cancel = new CancellationTokenSource(TestTimeout);
    async Task Drain() {
      await foreach (var update in stream.WithCancellation(cancel.Token)) observed.Add(update);
    }
    if (variant == "cancelled") {
      Task draining = Drain();
      await wire.EofReadStarted.Task.WaitAsync(TestTimeout);
      await cancel.CancelAsync();
      await Assert.ThrowsAnyAsync<OperationCanceledException>(() => draining);
    } else if (variant is "interrupted" or "max-tokens") {
      await Assert.ThrowsAsync<ProviderOperationException>(Drain);
    } else {
      await Drain();
    }

    Assert.Contains(observed.SelectMany(update => update.Contents), content => content is TextContent);
    Assert.Equal(finalOutput ?? 1L, AddUsage(observed).OutputTokenCount);
    var row = Assert.Single(store.ReadUsage(session).Recent);
    Assert.Equal(estimated, row.IsEstimate);
    if (finalOutput is long measured) Assert.Equal(measured, row.Tokens!.OutputTokens);
    else Assert.True(row.Tokens!.OutputTokens > 1);
  }

  [Theory]
  [InlineData("missing-stop", ProviderFailure.IncompleteResponse)]
  [InlineData("unframed-stop", ProviderFailure.IncompleteResponse)]
  [InlineData("max-tokens", ProviderFailure.IncompleteResponse)]
  [InlineData("wrong-finish", ProviderFailure.InvalidProviderResponse)]
  [InlineData("late-error", ProviderFailure.ProviderUnavailable)]
  [InlineData("early-done", ProviderFailure.InvalidProviderResponse)]
  [InlineData("unknown-block", ProviderFailure.InvalidProviderResponse)]
  [InlineData("dispose-error", ProviderFailure.ProviderUnavailable)]
  public async Task PartialAndFailedStreamsNeverPublishAnExecutableCall(string variant, ProviderFailure failure) {
    string afterTool = variant switch {
      "missing-stop" => Delta("tool_use"),
      "unframed-stop" => Delta("tool_use") + messageStop.TrimEnd('\n'),
      "max-tokens" => End("max_tokens"),
      "wrong-finish" => End(),
      "late-error" => End("tool_use") + Event("error", """{"error":{"type":"overloaded_error","message":"Service busy."}}"""),
      "early-done" => "data: [DONE]\n\n" + End("tool_use"),
      "unknown-block" => Event("content_block_start", """{"index":1,"content_block":{"type":"server_tool_use"}}"""),
      _ => End("tool_use")
    };
    using var stream = new FixtureStream(messageStart + ToolBlock(0) + afterTool, failDisposal: variant == "dispose-error");
    using var handler = new FakeHandler(Replies(stream));
    using var transport = new HttpClient(handler);
    var observed = new List<ChatResponseUpdate>();

    var error = await Assert.ThrowsAsync<ProviderOperationException>(() => CollectAsync(new(transport), State(), History(), Options(), observed));

    Assert.Equal(failure, error.Failure);
    Assert.Equal(variant is "missing-stop" or "unframed-stop" or "late-error"
        ? ProviderFailureKind.Transient : ProviderFailureKind.Permanent, error.FailureKind);
    Assert.All(observed, update => {
      Assert.Null(update.FinishReason);
      Assert.Null(LlmProviderContext.GetResponse(update));
      Assert.DoesNotContain(update.Contents, part => part is FunctionCallContent);
    });
    Assert.Equal(17, AddUsage(observed).InputTokenCount);
    Assert.True(stream.Disposed);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task EofWithoutMessageStopIsTransientEvenBeforeAnyOutput(bool withText) {
    using var stream = new FixtureStream(withText ? messageStart + textBlock : "");
    using var handler = new FakeHandler(Replies(stream));
    using var transport = new HttpClient(handler);
    var observed = new List<ChatResponseUpdate>();

    var error = await Assert.ThrowsAsync<ProviderOperationException>(() =>
        CollectAsync(new(transport), State(), History(), Options(), observed));

    Assert.Equal(ProviderFailure.IncompleteResponse, error.Failure);
    Assert.Equal(ProviderFailureKind.Transient, error.FailureKind);
    Assert.DoesNotContain(observed, update => update.FinishReason is not null);
  }

  [Fact]
  public async Task CopilotDoneSentinelAfterMessageStopIsAccepted() {
    using var stream = new FixtureStream(messageStart + textBlock + End() + "data: [DONE]\n\n");
    using var handler = new FakeHandler(Replies(stream));
    using var transport = new HttpClient(handler);

    List<ChatResponseUpdate> updates = await CollectAsync(new(transport), State(), History(), Options());

    Assert.Equal("Found it.", Assert.Single(updates.SelectMany(update => update.Contents).OfType<TextContent>()).Text);
    Assert.Equal(ChatFinishReason.Stop, updates[^1].FinishReason);
    Assert.True(stream.Disposed);
  }

  [Fact]
  public async Task PublishesFinalOnlyAfterCleanEofAndDisposal() {
    using var stream = new FixtureStream(messageStart + ToolBlock(0) + End("tool_use"));
    using var handler = new FakeHandler(Replies(stream));
    using var transport = new HttpClient(handler);
    int finals = 0;
    using var timeout = new CancellationTokenSource(TestTimeout);
    await foreach (ChatResponseUpdate update in new AnthropicInferenceClient(transport).GetStreamingResponseAsync(
        State(), History(), Options(), timeout.Token)) {
      if (update.FinishReason is null) {
        Assert.False(stream.Disposed);
      } else {
        Assert.True(stream.Disposed);
        Assert.Equal(ChatFinishReason.ToolCalls, update.FinishReason);
        finals++;
      }
    }
    Assert.Equal(1, finals);
    using var body = JsonDocument.Parse(Assert.Single(handler.Requests).Body);
    Assert.Equal(4096, body.RootElement.GetProperty("max_tokens").GetInt32());
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task HeldEofAfterPositiveTerminalCanBeCancelledOrTimeOut(bool cancel) {
    using var caller = new CancellationTokenSource(TestTimeout);
    string toolWithDiscardedField = ToolBlock(0).Replace("\"name\":\"lookup\"", "\"name\":\"lookup\",\"future\":\"lost\"", StringComparison.Ordinal);
    using var stream = new FixtureStream(messageStart + toolWithDiscardedField + End("tool_use"), holdEof: true);
    using var handler = new FakeHandler(Replies(stream));
    using var transport = new HttpClient(handler);
    var observed = new List<ChatResponseUpdate>();
    var client = new AnthropicInferenceClient(transport, cancel ? TestTimeout : TimeSpan.FromMilliseconds(200));
    Task reading = CollectAsync(client, State(), History(), Options(), observed, cancellationToken: caller.Token);
    await stream.EofReadStarted.Task.WaitAsync(TestTimeout);
    if (cancel) {
      await caller.CancelAsync();
      await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
    } else {
      var error = await Assert.ThrowsAsync<ProviderOperationException>(() => reading);
      Assert.Equal(ProviderFailure.ProviderUnavailable, error.Failure);
      Assert.Equal("Timed out waiting for the next provider stream event.", error.Reason);
      Assert.Equal(ProviderFailureKind.Transient, error.FailureKind);
    }
    Assert.DoesNotContain(observed, update => update.FinishReason is not null || update.Contents.Any(part => part is FunctionCallContent));
    Assert.All(observed, update => Assert.Null(ProviderResponseWarning.GetWarning(update)));
    Assert.True(stream.Disposed);
  }

  [Theory]
  [InlineData("rate_limit_error", ProviderFailure.RateLimited, true)]
  [InlineData("insufficient_quota", ProviderFailure.ProviderUnavailable, false)]
  public async Task HttpRateLimitPreservesStatusDelayAndRedactsCredentials(string code, ProviderFailure failure, bool retryable) {
    using var handler = new FakeHandler([() => new HttpResponseMessage(HttpStatusCode.TooManyRequests) {
      Content = new StringContent(JsonSerializer.Serialize(new { error = new { type = code, message = $"Error for {Bearer}" } })),
      Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(2)) }
    }]);
    using var transport = new HttpClient(handler);
    var error = await Assert.ThrowsAsync<ProviderOperationException>(() => CollectAsync(new(transport), State(), History(), Options()));
    Assert.Equal(failure, error.Failure);
    Assert.Equal(429, error.DiagnosticCause?.HttpStatus);
    Assert.Equal(retryable, error.IsRetryableRateLimit);
    Assert.Equal(retryable ? TimeSpan.FromSeconds(2) : null, error.RetryAfter);
    Assert.DoesNotContain(Bearer, error.Message, StringComparison.Ordinal);
    Assert.Contains("[redacted]", error.Message, StringComparison.Ordinal);
  }

  [Theory]
  [InlineData(false, false)]
  [InlineData(true, false)]
  [InlineData(true, true)]
  public async Task ProbeHeartbeatsDoNotExtendUsefulProgressDeadline(bool isProbe, bool failDisposal) {
    var clock = new ManualProviderClock();
    string ping = Event("ping", "{}");
    var stream = new PacedStream(clock, [messageStart, .. Enumerable.Repeat(ping, 10), textBlock + End()], failDisposal);
    using var handler = new FakeHandler(Replies(stream));
    using var transport = new HttpClient(handler);
    var updates = new List<ChatResponseUpdate>();
    Task Read() => CollectAsync(new(transport, probeTimeout, clock), State(), History(), Options(), updates, isProbe: isProbe);
    if (isProbe) {
      var error = await Assert.ThrowsAsync<ProviderOperationException>(Read);
      Assert.Equal(failDisposal ? ProviderFailureKind.Permanent : ProviderFailureKind.Transient, error.FailureKind);
      Assert.DoesNotContain(updates, update => update.FinishReason is not null);
    } else {
      await Read();
      Assert.Equal(ChatFinishReason.Stop, updates[^1].FinishReason);
    }
    Assert.True(stream.Disposed);
  }

  [Fact]
  public async Task ProbeUsefulTextProgressExtendsDeadline() {
    string start = messageStart + Event("content_block_start", """{"index":0,"content_block":{"type":"text","text":""}}""");
    string delta = Event("content_block_delta", """{"index":0,"delta":{"type":"text_delta","text":"x"}}""");
    var clock = new ManualProviderClock();
    var stream = new PacedStream(clock, [start, .. Enumerable.Repeat(delta, 10), BlockStop(0) + End()]);
    using var handler = new FakeHandler(Replies(stream));
    using var transport = new HttpClient(handler);
    var updates = await CollectAsync(new(transport, probeTimeout, clock), State(), History(), Options(), isProbe: true);
    Assert.Equal(10, updates.SelectMany(update => update.Contents).OfType<TextContent>().Count());
    Assert.Equal(ChatFinishReason.Stop, updates[^1].FinishReason);
    Assert.True(stream.Disposed);
  }

  [Fact]
  public async Task ProbeToolArgumentProgressExtendsDeadlineWithoutDraftConsumer() {
    string start = messageStart + Event("content_block_start", """{"index":0,"content_block":{"type":"tool_use","id":"call","name":"lookup","input":{}}}""");
    var clock = new ManualProviderClock();
    var stream = new PacedStream(clock, [start, .. Enumerable.Repeat(ToolDelta(0, " "), 10), ToolDelta(0, "{}") + BlockStop(0) + End("tool_use")]);
    using var handler = new FakeHandler(Replies(stream));
    using var transport = new HttpClient(handler);
    var updates = await CollectAsync(new(transport, probeTimeout, clock), State(), History(), Options(), isProbe: true);
    Assert.Equal(ChatFinishReason.ToolCalls, updates[^1].FinishReason);
    Assert.True(stream.Disposed);
  }

  [Fact]
  public async Task ToolArgumentOnlyWireProgressExtendsAnotherRequestsOutageDeadline() {
    var clock = new ManualProviderClock();
    string start = messageStart + Event("content_block_start", """{"index":0,"content_block":{"type":"tool_use","id":"call","name":"lookup","input":{}}}""");
    using var stream = new GatedArgumentStream(start, ToolDelta(0, "{}"), BlockStop(0) + End("tool_use"));
    using var database = new TemporaryDatabase();
    using var store = TestProfileSecrets.Open(database.Path);
    int sends = 0;
    using var handler = new ControlledProviderHandler((_, _) => Task.FromResult(Interlocked.Increment(ref sends) == 1
        ? new HttpResponseMessage(HttpStatusCode.OK) {
          Content = new StreamContent(stream) { Headers = { ContentType = new MediaTypeHeaderValue("text/event-stream") } }
        } : new HttpResponseMessage(HttpStatusCode.TooManyRequests) {
          Content = new StringContent("""{"error":{"type":"rate_limit_error","message":"slow down"}}"""),
          Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(30)) }
        }));
    const string copilotClientId = "fixture-client";
    using var manager = new ProviderManager(store, () => new Uri("http://127.0.0.1:1234/auth/callback"), handler,
        copilotClientId: copilotClientId, retryClock: clock);
    ProviderConnection connection = await manager.AddGitHubCopilotAsync("Anthropic fixture");
    ProviderState state = store.Providers.SetCredentials(connection.Id, 0, new(copilotClientId, "42", "fixture"),
        new(null, Bearer, "synthetic-github-access", null, DateTimeOffset.UtcNow.AddHours(1), []));
    Assert.True(store.Providers.SaveCatalog(connection.Id, state.Generation, new(connection.Id, DateTimeOffset.UtcNow,
        [new(Model, "Claude", Api: LlmApi.AnthropicMessages)])));
    using var client = manager.CreateChatClient(connection, LlmApi.AnthropicMessages);
    using var stopRunning = new CancellationTokenSource(TestTimeout);
    using var stopWaiting = new CancellationTokenSource(TestTimeout);
    var updates = new List<ChatResponseUpdate>();
    Task running = CollectAsync(updates, stopRunning.Token);
    try {
      await stream.WaitingForArguments.Task.WaitAsync(TestTimeout);
      Task queued = CollectAsync([], stopWaiting.Token);
      Assert.Equal(TimeSpan.FromMinutes(10), await clock.NextDelayAsync());
      Assert.Equal(1, manager.ReadHealth(connection.Id).WaitingCount);
      clock.Advance(TimeSpan.FromMinutes(9));
      stream.ReleaseArguments.TrySetResult();
      await stream.WaitingForEnding.Task.WaitAsync(TestTimeout);

      Assert.Equal(clock.GetUtcNow(), manager.ReadHealth(connection.Id).LastUsefulProgressAt);
      clock.Advance(TimeSpan.FromMinutes(1));
      Assert.Equal(1, manager.ReadHealth(connection.Id).WaitingCount);
      Assert.False(queued.IsCompleted);
      Assert.Equal(2, Volatile.Read(ref sends));

      stream.ReleaseEnding.TrySetResult();
      await running.WaitAsync(TestTimeout);
      Assert.Equal(ChatFinishReason.ToolCalls, updates[^1].FinishReason);
      Assert.All(updates[..^1], update => Assert.All(update.Contents, part => Assert.IsType<UsageContent>(part)));
      await stopWaiting.CancelAsync();
      await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(TestTimeout));
    } finally {
      await stopWaiting.CancelAsync();
      stream.ReleaseArguments.TrySetResult();
      stream.ReleaseEnding.TrySetResult();
      await manager.ShutdownAsync().WaitAsync(TestTimeout);
    }
    async Task CollectAsync(List<ChatResponseUpdate> observed, CancellationToken cancellation) {
      await foreach (ChatResponseUpdate update in client.GetStreamingResponseAsync(History(), Options(), cancellation))
        observed.Add(update);
    }
  }

  private static string WithoutBreakpoint(JsonElement block) {
    var copy = JsonNode.Parse(block.GetRawText())!.AsObject();
    Assert.True(copy.Remove("cache_control"));
    return copy.ToJsonString();
  }

  private static void AssertEphemeralBreakpoint(JsonElement block) {
    Assert.True(block.TryGetProperty("cache_control", out var control), $"Missing breakpoint: {block.GetRawText()}");
    Assert.Equal("type", Assert.Single(control.EnumerateObject()).Name);
    Assert.Equal("ephemeral", control.GetProperty("type").GetString());
  }

  private static async Task<List<ChatResponseUpdate>> ReadStreamAsync(string events) {
    using var handler = new FakeHandler(Replies(new FixtureStream(events)));
    using var transport = new HttpClient(handler);
    return await CollectAsync(new(transport), State(), History(), Options());
  }

  private static async Task<List<ChatResponseUpdate>> CollectAsync(AnthropicInferenceClient client, ProviderState state,
      ChatMessage[] history, ChatOptions options, List<ChatResponseUpdate>? updates = null,
      bool isProbe = false, CancellationToken cancellationToken = default) {
    updates ??= [];
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    timeout.CancelAfter(TestTimeout);
    await foreach (ChatResponseUpdate update in client.GetStreamingResponseAsync(state, history, options, timeout.Token, isProbe))
      updates.Add(update);
    return updates;
  }

  private static UsageDetails AddUsage(IEnumerable<ChatResponseUpdate> updates) {
    var total = new UsageDetails();
    foreach (UsageContent usage in updates.SelectMany(update => update.Contents).OfType<UsageContent>())
      total.Add(usage.Details);
    return total;
  }

  private static ChatOptions Options() => new() { ModelId = Model,
    Tools = [AIFunctionFactory.Create((string key) => key, "lookup")] };

  private static ChatMessage[] History() => [new(ChatRole.User, "hello")];

  private static ProviderState State(int? maxOutputTokens = null) {
    var id = Guid.NewGuid();
    return new(new(id, "Copilot", ProviderRoute.GitHubCopilot, LlmApi.AnthropicMessages,
        new("https://copilot.example.test/"), AuthenticationMethod.OAuth), 4, 2, null,
        new(null, Bearer, null, null, null, []), false, maxOutputTokens is null ? null :
          new ProviderModelCatalog(id, DateTimeOffset.UtcNow, [new(Model, "Claude", MaxOutputTokens: maxOutputTokens)]));
  }

  private static string Event(string name, string body) => $"event: {name}\ndata: {{\"type\":\"{name}\"" +
      (body == "{}" ? "}" : "," + body[1..].Replace("\n", "", StringComparison.Ordinal)) + "\n\n";

  private static string WarningBlock(string block, string delta) =>
      Event("content_block_start", $$"""{"index":0,"content_block":{{block}}}""") +
      (delta.Length == 0 ? "" : Event("content_block_delta", $$"""{"index":0,"delta":{{delta}}}""")) + BlockStop(0);

  private static string BlockStop(int index) => Event("content_block_stop", $$"""{"index":{{index}}}""");

  private static string ToolBlock(int index) => Event("content_block_start", JsonSerializer.Serialize(new {
    index, content_block = new { type = "tool_use", id = "toolu_lookup", name = "lookup", input = new { } }
  })) + ToolDelta(index, "{\"key\":") + ToolDelta(index, "\"key\"}") + BlockStop(index);

  private static string InitialToolBlock() => Event("content_block_start", """{"index":0,"content_block":{"type":"tool_use","id":"toolu_lookup","name":"lookup","input":{"key":"initial"}}}""")
      + BlockStop(0);

  private static string ToolDelta(int index, string fragment) => Event("content_block_delta", JsonSerializer.Serialize(new {
    index, delta = new { type = "input_json_delta", partial_json = fragment }
  }));

  private static string Delta(string reason) => Event("message_delta", JsonSerializer.Serialize(new {
    delta = new { stop_reason = reason }, usage = new { output_tokens = 7 }
  }));

  private static string End(string reason = "end_turn") => Delta(reason) + messageStop;

  private static IEnumerable<Func<HttpResponseMessage>> Replies(params Stream[] streams) => streams.Select<Stream, Func<HttpResponseMessage>>(stream => () =>
      new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) {
        Headers = { ContentType = new MediaTypeHeaderValue("text/event-stream") }
      } });

  private sealed record CapturedRequest(string Endpoint, string? Authorization, string? AnthropicVersion,
      string? Initiator, string? VisionRequest, string Body);

  private sealed class FakeHandler(IEnumerable<Func<HttpResponseMessage>> responses) : HttpMessageHandler {
    private readonly Queue<Func<HttpResponseMessage>> replies = new(responses);
    internal List<CapturedRequest> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
      Requests.Add(new(request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(), Header("anthropic-version"),
          Header("x-initiator"), Header("copilot-vision-request"), await request.Content!.ReadAsStringAsync(cancellationToken)));
      return replies.Dequeue()();

      string? Header(string key) => request.Headers.TryGetValues(key, out var values) ? values.Single() : null;
    }
  }

  private sealed class PacedStream(ManualProviderClock clock, IEnumerable<string> events, bool failDisposal = false) : MemoryStream {
    private readonly Queue<byte[]> chunks = new(events.Select(Encoding.UTF8.GetBytes));
    private byte[]? current;
    private int offset;
    internal bool Disposed { get; private set; }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) {
      if (current is null) {
        if (!chunks.TryDequeue(out current)) return ValueTask.FromResult(0);
        clock.Advance(TimeSpan.FromMilliseconds(100));
        cancellationToken.ThrowIfCancellationRequested();
        offset = 0;
      }
      int count = Math.Min(buffer.Length, current.Length - offset);
      current.AsMemory(offset, count).CopyTo(buffer);
      offset += count;
      if (offset == current.Length) current = null;
      return ValueTask.FromResult(count);
    }

    protected override void Dispose(bool disposing) {
      base.Dispose(disposing);
      if (Disposed) return;
      Disposed = true;
      if (failDisposal) throw new IOException("test-only disposal detail");
    }
  }

  private sealed class GatedArgumentStream(string start, string arguments, string ending)
      : MemoryStream(Encoding.UTF8.GetBytes(start + arguments + ending)) {
    private readonly int argumentStart = Encoding.UTF8.GetByteCount(start);
    private readonly int endingStart = Encoding.UTF8.GetByteCount(start + arguments);
    internal TaskCompletionSource WaitingForArguments { get; } = Signal();
    internal TaskCompletionSource ReleaseArguments { get; } = Signal();
    internal TaskCompletionSource WaitingForEnding { get; } = Signal();
    internal TaskCompletionSource ReleaseEnding { get; } = Signal();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) {
      if (Position == argumentStart) {
        WaitingForArguments.TrySetResult();
        await ReleaseArguments.Task.WaitAsync(cancellationToken);
      }
      if (Position == endingStart) {
        WaitingForEnding.TrySetResult();
        await ReleaseEnding.Task.WaitAsync(cancellationToken);
      }
      long boundary = Position < argumentStart ? argumentStart : Length;
      if (Position >= argumentStart && Position < endingStart)
        boundary = endingStart;
      return await base.ReadAsync(buffer[..(int)Math.Min(buffer.Length, boundary - Position)], cancellationToken);
    }
  }

  private sealed class FixtureStream(string sse, bool holdEof = false, bool failDisposal = false) : MemoryStream(Encoding.UTF8.GetBytes(sse)) {
    internal bool Disposed { get; private set; }
    internal TaskCompletionSource EofReadStarted { get; } = Signal();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) {
      if (holdEof && Position == Length) {
        EofReadStarted.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        return 0;
      }
      return await base.ReadAsync(buffer, cancellationToken);
    }

    protected override void Dispose(bool disposing) {
      base.Dispose(disposing);
      if (Disposed) return;
      Disposed = true;
      if (failDisposal) throw new IOException("test-only disposal detail");
    }
  }
}
