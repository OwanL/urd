using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Urd.Backend.Tests.Support;
using Urd.Core.Providers;
using Urd.Core.Tools;
using Urd.Core.Usage;
using Xunit;
using static Urd.Backend.Tests.Support.OpenAIStreams;
using static Urd.Backend.Tests.Support.ProviderModelStreams;
using static Urd.Backend.Tests.Support.TestAsync;

#pragma warning disable MEAI001

namespace Urd.Backend.Tests.Providers;

public sealed class OpenAIInferenceClientTests {
  [Fact]
  public async Task PlanDiscoveryRetainsAccountReasoningLevels() {
    using var handler = new ScriptedOpenAIHandler("""
        {"models":[{"slug":"fixture-model","visibility":"list","supported_reasoning_levels":[
          {"effort":"low","description":"Low"},{"effort":"xhigh"},{"effort":"max"},{"effort":"max"},
          {"effort":"unknown"},null,{},42]},
          {"slug":"empty","visibility":"list","supported_reasoning_levels":[]},
          {"slug":"missing","visibility":"list"}]}
        """, "application/json");
    using var http = new HttpClient(handler);
    IReadOnlyList<ProviderModel> models = await new OpenAIModelProbe(http).GetModelsAsync(
        State(route: ProviderRoute.ChatGpt).Connection, null, default);

    Assert.Collection(models,
        model => Assert.Equal(["low", "xhigh", "max"], model.ReasoningEfforts),
        model => Assert.Empty(model.ReasoningEfforts!),
        model => Assert.Null(model.ReasoningEfforts));
  }

  [Theory]
  [InlineData(LlmApi.OpenAIResponses, "max", "max")]
  [InlineData(LlmApi.OpenAIResponses, "extraHigh", "xhigh")]
  [InlineData(LlmApi.OpenAIChatCompletions, "max", "max")]
  [InlineData(LlmApi.OpenAIChatCompletions, "minimal", "minimal")]
  public async Task SavedEffortUsesNativeWireSpelling(LlmApi api, string selectionEffort, string wireEffort) {
    using var handler = new ScriptedOpenAIHandler(api == LlmApi.OpenAIResponses ? Responses([Message]) : ChatStream());
    using var http = new HttpClient(handler);
    ProviderState state = State(api);
    var selection = new LlmSelection(state.Connection, "fixture-model", selectionEffort, ModelFamily.Other, true);
    selection.Validate();

    await foreach (var _ in new OpenAIInferenceClient(http).GetStreamingResponseAsync(
        state, History(), selection.CreateChatOptions(), default)) { /* Drain to read the native options. */ }

    using var body = JsonDocument.Parse(Assert.Single(handler.Requests).Body);
    JsonElement effort = api == LlmApi.OpenAIResponses ? body.RootElement.GetProperty("reasoning").GetProperty("effort")
        : body.RootElement.GetProperty("reasoning_effort");
    Assert.Equal(wireEffort, effort.GetString());
  }

  [Theory]
  [InlineData(ProviderRoute.ChatGpt, LlmApi.OpenAIResponses, "developer")]
  [InlineData(ProviderRoute.OpenAI, LlmApi.OpenAIResponses, "system")]
  [InlineData(ProviderRoute.Custom, LlmApi.OpenAIChatCompletions, "system")]
  public async Task InstructionsUseRouteAppropriateRolesWithoutMutatingSavedHistory(
      ProviderRoute route, LlmApi api, string expectedRole) {
    ChatMessage[] history = [new(ChatRole.System, "first instruction"),
        new(ChatRole.System, "second instruction"), new(ChatRole.User, "hello")];
    using var handler = new ScriptedOpenAIHandler(api == LlmApi.OpenAIResponses
        ? Responses([Message]) : ChatStream());
    using var http = new HttpClient(handler);

    await foreach (var _ in new OpenAIInferenceClient(http).GetStreamingResponseAsync(
        State(api, route), history, Options(), default)) { /* Drain before reading the wire. */ }

    using var document = JsonDocument.Parse(Assert.Single(handler.Requests).Body);
    JsonElement input = document.RootElement.GetProperty(api == LlmApi.OpenAIResponses ? "input" : "messages");
    Assert.Equal([expectedRole, expectedRole, "user"],
        input.EnumerateArray().Select(item => item.GetProperty("role").GetString()));
    Assert.Equal([ChatRole.System, ChatRole.System, ChatRole.User], history.Select(message => message.Role));
  }

  [Theory]
  [InlineData(ProviderRoute.OpenAI, LlmApi.OpenAIResponses)]
  [InlineData(ProviderRoute.Custom, LlmApi.OpenAIChatCompletions)]
  [InlineData(ProviderRoute.ChatGpt, LlmApi.OpenAIResponses)]
  public async Task BrowserOptionalArgumentsRemainOptionalOnWire(ProviderRoute route, LlmApi api) {
    using var handler = new ScriptedOpenAIHandler(api == LlmApi.OpenAIResponses ? Responses([Message]) : ChatStream());
    using var http = new HttpClient(handler);
    var options = Options();
    options.Tools = [AgentToolDeclaration.Create(new BrowserTool(null!))];

    await foreach (var _ in new OpenAIInferenceClient(http).GetStreamingResponseAsync(
        State(api, route), History(), options, default)) { /* Drain before reading the wire. */ }

    using var document = JsonDocument.Parse(Assert.Single(handler.Requests).Body);
    JsonElement tool = Assert.Single(document.RootElement.GetProperty("tools").EnumerateArray());
    if (route == ProviderRoute.ChatGpt)
      tool = Assert.Single(tool.GetProperty("tools").EnumerateArray());
    else if (api == LlmApi.OpenAIChatCompletions)
      tool = tool.GetProperty("function");
    Assert.Equal("browser", tool.GetProperty("name").GetString());
    Assert.True(tool.TryGetProperty("strict", out JsonElement strict));
    Assert.False(strict.GetBoolean());
    AssertBrowserSchema(tool.GetProperty("parameters"));
  }

  [Theory]
  [InlineData(true, true)]
  [InlineData("true", true)]
  [InlineData(null, true)]
  [InlineData(false, false)]
  public async Task ChatGptNamespaceRejectsStrictRequestsButAcceptsExplicitOptOut(object? strict, bool rejected) {
    using var handler = new ScriptedOpenAIHandler(Responses([Message]));
    using var http = new HttpClient(handler);
    var options = Options();
    options.Tools = [AIFunctionFactory.Create((string key) => key, new AIFunctionFactoryOptions {
      Name = "lookup",
      AdditionalProperties = new Dictionary<string, object?> { ["strict"] = strict }
    })];
    if (rejected) {
      var error = await Assert.ThrowsAsync<ProviderOperationException>(async () => {
        await foreach (var _ in new OpenAIInferenceClient(http).GetStreamingResponseAsync(
            State(route: ProviderRoute.ChatGpt), History(), options, default)) { /* Rejected before the wire. */ }
      });

      Assert.Equal(ProviderFailure.InvalidProviderResponse, error.Failure);
      Assert.Empty(handler.Requests);
      return;
    }

    await foreach (var _ in new OpenAIInferenceClient(http).GetStreamingResponseAsync(
        State(route: ProviderRoute.ChatGpt), History(), options, default)) { /* Drain to read the namespace request. */ }

    using var document = JsonDocument.Parse(Assert.Single(handler.Requests).Body);
    JsonElement namespaceTool = Assert.Single(document.RootElement.GetProperty("tools").EnumerateArray());
    Assert.Equal("namespace", namespaceTool.GetProperty("type").GetString());
    JsonElement function = Assert.Single(namespaceTool.GetProperty("tools").EnumerateArray());
    Assert.Equal("lookup", function.GetProperty("name").GetString());
    Assert.False(function.GetProperty("strict").GetBoolean());
  }

  internal static void AssertBrowserSchema(JsonElement schema) {
    Assert.Equal(new[] { "action" }, schema.GetProperty("required").EnumerateArray().Select(value => value.GetString()));
    Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
    JsonElement properties = schema.GetProperty("properties");
    Assert.Equal("boolean", properties.GetProperty("background").GetProperty("type").GetString());
    Assert.Equal("string", properties.GetProperty("url").GetProperty("type").GetString());
    JsonElement item = properties.GetProperty("form").GetProperty("items");
    Assert.Equal(new[] { "ref", "value" }, item.GetProperty("required").EnumerateArray().Select(value => value.GetString()));
    Assert.False(item.GetProperty("additionalProperties").GetBoolean());
    JsonElement type = item.GetProperty("properties").GetProperty("type");
    Assert.Equal("string", type.GetProperty("type").GetString());
    Assert.Equal(new[] { "text", "checkbox", "select" }, type.GetProperty("enum").EnumerateArray().Select(value => value.GetString()));
  }

  [Fact]
  public async Task OpenCodeGoSendsOneSessionHeaderPerConversationOnlyOnTheKeyedGoRoute() {
    var state = new ProviderState(new(Guid.NewGuid(), "Renamed", ProviderRoute.Custom, LlmApi.OpenAIChatCompletions,
        new Uri("https://opencode.ai/inference/go/openai/v1/"), AuthenticationMethod.ApiKey),
        7, 2, null, new("synthetic-key", null, null, null, null, []), false, null);
    var sessions = new List<string?>();
    using var handler = new ControlledProviderHandler((request, _) => {
      string? session = request.Headers.TryGetValues("x-opencode-session", out var values) ? Assert.Single(values) : null;
      sessions.Add(session);
      if (session is not null) {
        Assert.Equal(new Uri("https://opencode.ai/inference/go/openai/v1/chat/completions"), request.RequestUri);
        Assert.Equal("Bearer synthetic-key", request.Headers.Authorization?.ToString());
        Assert.StartsWith("Urd/", request.Headers.UserAgent.ToString(), StringComparison.Ordinal);
      }
      return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
        RequestMessage = request, Content = new StringContent(ChatStream(), System.Text.Encoding.UTF8, "text/event-stream")
      });
    });
    using var http = new HttpClient(handler);
    var client = new OpenAIInferenceClient(http);
    async Task SendAsync(ProviderState target, Guid? id) {
      var options = Options();
      if (id.HasValue) options.AdditionalProperties = new() { [ModelConversation.SessionIdProperty] = id.Value };
      await foreach (var _ in client.GetStreamingResponseAsync(target, History(), options, default)) { /* Drain the exchange. */ }
    }
    Guid first = Guid.NewGuid();
    await SendAsync(state, first);
    await SendAsync(state, first);
    await SendAsync(state, Guid.NewGuid());
    await SendAsync(state, null);
    await SendAsync(state with { Connection = state.Connection with { Endpoint = new("https://other.invalid/v1/") } }, first);
    Assert.False(string.IsNullOrWhiteSpace(sessions[0]));
    Assert.Equal(sessions[0], sessions[1]);
    Assert.NotEqual(sessions[0], sessions[2]);
    Assert.False(string.IsNullOrWhiteSpace(sessions[3]));
    Assert.Null(sessions[4]);
    Assert.All(handler.Requests, request => Assert.DoesNotContain(ModelConversation.SessionIdProperty, request.Body));
  }

  [Fact]
  public async Task OpenAIApiKeyRouteDoesNotSendSessionIdentity() {
    Guid sessionId = Guid.NewGuid();
    var options = Options();
    options.AdditionalProperties = new() { [ModelConversation.SessionIdProperty] = sessionId };
    var state = new ProviderState(
        new(Guid.NewGuid(), "OpenAI", ProviderRoute.OpenAI, LlmApi.OpenAIResponses,
            new Uri("https://api.openai.com/v1/"), AuthenticationMethod.ApiKey),
        7, 2, null, new("synthetic-key", null, null, null, null, []), false, null);
    using var handler = new ScriptedOpenAIHandler(Responses([Message]));
    using var http = new HttpClient(handler);

    await foreach (var _ in new OpenAIInferenceClient(http).GetStreamingResponseAsync(
        state, History(), options, default)) { /* Drain before reading the wire. */ }

    ScriptedOpenAIRequest request = Assert.Single(handler.Requests);
    Assert.Equal("Bearer synthetic-key", request.Authorization);
    Assert.Empty(request.SessionIds!);
    using var document = JsonDocument.Parse(request.Body);
    Assert.DoesNotContain(ModelConversation.SessionIdProperty, document.RootElement.GetRawText(), StringComparison.OrdinalIgnoreCase);
    Assert.DoesNotContain("session-id", request.Body, StringComparison.OrdinalIgnoreCase);
    Assert.DoesNotContain(sessionId.ToString(), request.Body, StringComparison.OrdinalIgnoreCase);
  }

  [Theory]
  [InlineData("response.failed", ProviderFailure.ProviderUnavailable)]
  [InlineData("response.incomplete", ProviderFailure.IncompleteResponse)]
  public async Task ResponsesFailureNeverReleasesCalls(string terminal, ProviderFailure failure) =>
      await Rejected(Responses([Message, Call], terminal), failure, options: Options(tools: true));

  [Theory]
  [InlineData("response.completed")]
  [InlineData("response.incomplete")]
  [InlineData("response.output_text.delta")]
  [InlineData("response.function_call_arguments.delta")]
  [InlineData("response.failed", "insufficient_quota")]
  [InlineData("error", "invalid_request_error")]
  [InlineData("error", "api_error")]
  [InlineData("error", "server_error", true)]
  public async Task ConflictingUpdatesAfterErrorInvalidateTheStreamAndWithholdCalls(string type, string? code = null,
      bool appendDelta = false) {
    string wire = Responses([Message, Call], terminal: null) +
        Event("error", new { type = "error", sequence_number = 4, code = "server_error", message = "private failure" });
    string delta = Event("response.output_text.delta", new {
      type = "response.output_text.delta", sequence_number = 6, item_id = "msg_fixture", output_index = 0,
      content_index = 0, delta = "never show"
    });
    wire += type switch {
      "error" => Event(type, new { type, sequence_number = 5, code, message = "private failure" }),
      "response.output_text.delta" => delta,
      "response.failed" => FailedResponse(5, code: code!),
      "response.function_call_arguments.delta" => Event(type, new {
        type, sequence_number = 5, output_index = 1, item_id = "fc_fixture", delta = "{}"
      }),
      _ => Event(type, new {
        type, sequence_number = 5, response = new {
          id = "resp_fixture", @object = "response", created_at = 1700000000, model = "fixture-model",
          status = type.Split('.')[1], output = Array.Empty<object>()
        }
      })
    };
    if (appendDelta) wire += delta;
    List<ProviderDiagnostic> diagnostics = [];
    var failure = await Rejected(wire, ProviderFailure.InvalidProviderResponse, options: Options(tools: true),
        reason: "response update after terminal", diagnose: diagnostics.Add, expectedText: "hello");
    Assert.Equal(ProviderFailureKind.Permanent, failure.FailureKind);
    var diagnostic = Assert.Single(diagnostics);
    Assert.Equal(ProviderStreamTerminalKind.StandaloneError, diagnostic.SdkTerminal);
    Assert.Equal(ProviderStreamTerminalErrorCode.ServerError, diagnostic.StreamFailure?.Code);
    Assert.DoesNotContain("private failure", JsonSerializer.Serialize(diagnostic), StringComparison.Ordinal);
  }

  [Theory]
  [InlineData("resp_other", null)]
  [InlineData("resp_fixture", "different-field")]
  public async Task RepeatedFailureMustReferToTheSameResponseAndParameter(string responseId, string? param) {
    string wire = ResponseStream(terminal: "error") + Event("error", new {
      type = "error", sequence_number = 3, response_id = responseId, code = "server_error", message = "synthetic-private", param
    });
    var failure = await Rejected(wire, ProviderFailure.InvalidProviderResponse, reason: "response update after terminal");
    Assert.Equal(ProviderFailureKind.Permanent, failure.FailureKind);
  }

  [Theory]
  [InlineData("error")]
  [InlineData("response.failed")]
  [InlineData("response.completed")]
  [InlineData("response.incomplete")]
  [InlineData("duplicate")]
  public async Task UnrelatedOrRepeatedEnvelopeCannotSupplyUsageOrAuthorizeRetry(string scenario) {
    string wire = ResponseStream(terminal: null) + (scenario switch {
      "error" => Event("error", new { type = "error", sequence_number = 2, response_id = "resp_other", code = "server_error" }),
      "response.failed" => FailedResponse(2, "resp_other", 99),
      "response.completed" or "response.incomplete" => Event(scenario, new {
        type = scenario, sequence_number = 2, response = new {
          id = "resp_other", @object = "response", created_at = 1700000000, model = "fixture-model",
          status = scenario.Split('.')[1], output = new[] { JsonSerializer.Deserialize<JsonElement>(Message) },
          usage = new { input_tokens = 97, output_tokens = 2, total_tokens = 99 }
        }
      }),
      _ => FailedResponse(2) + FailedResponse(3, totalTokens: 99)
    });
    using var handler = new ScriptedOpenAIHandler(wire);
    using var http = new HttpClient(handler);
    List<long?> totals = [];
    var rejection = await Assert.ThrowsAsync<ProviderOperationException>(async () => {
      await foreach (var update in new OpenAIInferenceClient(http).GetStreamingResponseAsync(State(), History(), Options(), default)) {
        Assert.Null(update.FinishReason);
        totals.AddRange(update.Contents.OfType<UsageContent>().Select(report => report.Details.TotalTokenCount));
      }
    });
    Assert.Equal(ProviderFailure.InvalidProviderResponse, rejection.Failure);
    Assert.Equal(ProviderFailureKind.Permanent, rejection.FailureKind);
    if (scenario == "duplicate") Assert.Equal(13, Assert.Single(totals));
    else Assert.Empty(totals);
  }

  [Fact]
  public async Task ErrorAfterSuccessStillInvalidatesTheResponseAndWithholdsCalls() {
    string error = Event("error", new { type = "error", sequence_number = 5, code = "server_error" });
    var failure = await Rejected(Responses([Message, Call]) + error, ProviderFailure.InvalidProviderResponse,
        options: Options(tools: true), reason: "response update after terminal");
    Assert.Equal(ProviderFailureKind.Permanent, failure.FailureKind);
  }

  [Theory]
  [InlineData(ProviderRoute.ChatGpt, false, false)]
  [InlineData(ProviderRoute.ChatGpt, true, true)]
  [InlineData(ProviderRoute.Custom, true, false)]
  public async Task LongReasoningRequiresBothAnUnbrokenStreakAndASavedChatGptResult(
      ProviderRoute route, bool ready, bool interveningMessage) {
    string[] items = [.. Enumerable.Range(0, 160).Select(i => Reasoning.Replace("rs_fixture", $"rs_{i}"))];
    if (interveningMessage)
      items[80] = Message;
    using var handler = new ScriptedOpenAIHandler(Responses(items, text: interveningMessage ? "hello" : ""));
    using var http = new HttpClient(handler);
    var options = Options();
    options.AdditionalProperties = new() {
      [ProviderRequests.BackgroundResultProperty] = ready ? Task.CompletedTask : Signal().Task
    };
    var client = new OpenAIInferenceClient(http);
    LlmProviderResponse? response = null;
    await foreach (var update in client.GetStreamingResponseAsync(State(route: route), History(), options, default))
      response = LlmProviderContext.GetResponse(update) ?? response;
    Assert.NotNull(response);
    Assert.DoesNotContain(ProviderRequests.BackgroundResultProperty, Assert.Single(handler.Requests).Body, StringComparison.Ordinal);
  }

  [Theory]
  [InlineData(ProviderRoute.ChatGpt, false, 2, "Timed out waiting for the first response event")]
  [InlineData(ProviderRoute.ChatGpt, true, 10, "No response data for 45 seconds")]
  [InlineData(ProviderRoute.Custom, true, 2, "Stream timed out")]
  public async Task OnlyStartedChatGptStreamsGetTheLongerModelDeadline(ProviderRoute route, bool started, int minutes,
      string reason) {
    var clock = new ManualProviderClock();
    string wire = started ? Responses(terminal: null, itemDone: false) : "";
    using var handler = new ScriptedOpenAIHandler(wire) { HoldAtEnd = true };
    using var http = new HttpClient(handler);
    using var stop = new CancellationTokenSource(TestTimeout);
    List<ProviderDiagnostic> diagnostics = [];
    var client = new OpenAIInferenceClient(http, readClock: clock, diagnose: diagnostics.Add);
    Task request = ReadAsync();
    await handler.ReachedEnd.Task.WaitAsync(TestTimeout);
    Assert.Equal(TimeSpan.FromMinutes(minutes), await clock.NextDelayAsync());
    bool watchHeartbeat = route == ProviderRoute.ChatGpt && started;
    clock.Advance(watchHeartbeat ? TimeSpan.FromSeconds(45) : TimeSpan.FromMinutes(minutes));
    var failure = await Assert.ThrowsAsync<ProviderOperationException>(() => request.WaitAsync(TestTimeout));
    Assert.Equal(ProviderFailure.ProviderUnavailable, failure.Failure);
    Assert.Equal(watchHeartbeat ? ProviderFailureKind.TransportStalled : ProviderFailureKind.Transient, failure.FailureKind);
    Assert.Equal(reason, Assert.Single(diagnostics).RetryReason());
    Assert.Equal(1, handler.StreamDisposals);

    async Task ReadAsync() {
      await foreach (var update in client.GetStreamingResponseAsync(State(route: route), History(), Options(), stop.Token))
        Assert.Null(update.FinishReason);
    }
  }

  [Theory]
  [InlineData(54, true, false)]
  [InlineData(121, false, false)]
  [InlineData(121, false, true)]
  [InlineData(111, false, false, 45)] // Both deadlines expire together; do not replay.
  public async Task ChatGptHeartbeatsKeepTransportAliveButCannotExtendModelWait(int beats, bool completes, bool status,
      int finalSilenceSeconds = 0) {
    var clock = new ManualProviderClock();
    var health = new ProviderHealth(clock, () => 1);
    Guid agent = Guid.NewGuid();
    using var attempt = await health.EnterAsync(agent, null, false, null, default);
    string response = Responses();
    int split = response.IndexOf("event: response.output_text.delta", StringComparison.Ordinal);
    string beat = status ? response[..split].Replace("response.created", "response.in_progress") : ": keep-alive\n\n";
    string heartbeats = string.Concat(Enumerable.Repeat(beat, beats));
    using var handler = new ScriptedOpenAIHandler(response.Insert(split, heartbeats)) {
      BeforeRead = offset => {
        if (offset < split) return split;
        if (offset == split + 24 * beat.Length)
          Assert.Equal(new ProviderHealthSlowStream(agent, DateTimeOffset.UnixEpoch.AddMinutes(10)),
              Assert.Single(health.Read().SlowStreams));
        if (offset >= split + heartbeats.Length) {
          if (finalSilenceSeconds > 0) clock.Advance(TimeSpan.FromSeconds(finalSilenceSeconds));
          return int.MaxValue;
        }
        // The SDK can split a heartbeat across two buffers. Charge the wait only once per frame.
        int withinBeat = (offset - split) % beat.Length;
        if (withinBeat == 0) clock.Advance(TimeSpan.FromSeconds(5));
        return beat.Length - withinBeat;
      }
    };
    using var http = new HttpClient(handler);
    using var stop = new CancellationTokenSource(TestTimeout);
    List<ProviderDiagnostic> diagnostics = [];
    var client = new OpenAIInferenceClient(http, diagnose: diagnostics.Add, readClock: clock);
    var output = new List<string>();
    if (completes) {
      await ReadAsync();
      Assert.Equal("hello", string.Concat(output));
    } else {
      var failure = await Assert.ThrowsAsync<ProviderOperationException>(ReadAsync);
      Assert.Equal(ProviderFailureKind.Stalled, failure.FailureKind);
      Assert.Empty(output);
    }
    Assert.Equal(1, handler.StreamDisposals);
    Assert.Equal(0, clock.PendingTimers);
    Assert.Equal(["stream-slow", completes ? "stream-progress-resumed" : "stream-idle-timeout"],
        diagnostics.Select(item => item.Stage));
    Assert.Null(diagnostics[0].Failure);
    Assert.Equal(200, diagnostics[0].HttpStatus);
    var warning = Assert.IsType<ProviderStreamActivity>(diagnostics[0].StreamActivity);
    Assert.Equal(120_000, warning.ModelIdleMs);
    Assert.Equal(0, warning.ModelUpdates);
    Assert.Equal(status ? 0 : 24, warning.CommentLines);
    Assert.Equal(status ? 25 : 1, warning.StatusEvents);
    Assert.Equal(0, warning.OutputEvents);
    Assert.Equal(status, warning.SdkUpdates > 1);
    Assert.InRange(warning.BodyBytes, split + 23 * beat.Length + 1, split + 24 * beat.Length);
    var last = Assert.IsType<ProviderStreamActivity>(diagnostics[1].StreamActivity);
    Assert.Equal(completes ? 270_000 : 600_000, last.ModelIdleMs);
    Assert.Equal(completes ? 1 : 0, last.ModelUpdates);
    Assert.Equal(completes, health.Read().SlowStreams.Count == 0);
    Assert.DoesNotContain("resp_fixture", JsonSerializer.Serialize(diagnostics), StringComparison.Ordinal);
    Assert.DoesNotContain("keep-alive", JsonSerializer.Serialize(diagnostics), StringComparison.Ordinal);

    async Task ReadAsync() {
      await foreach (var update in client.GetStreamingResponseAsync(State(route: ProviderRoute.ChatGpt), History(), Options(), stop.Token,
          onSlowStream: attempt.SetSlowStream))
        if (update.Text.Length > 0) output.Add(update.Text);
    }
  }

  [Fact]
  public void SplitEventFieldsDistinguishWireOutputFromSdkProgressWithoutRecordingContent() {
    var activity = new ResponsesStreamActivity(TimeProvider.System, null, null, null);
    byte[] bytes = System.Text.Encoding.UTF8.GetBytes(
        ": ping\r\nevent: response.in_progress\r\ndata: private\n\nevent:response.function_call_arguments.delta\n" +
        $"event: private.{new string('x', 100)}\nevent: response.completed\r");
    for (int offset = 0; offset < bytes.Length; offset++) activity.RecordBytes(bytes.AsSpan(offset, 1));
    var snapshot = activity.Snapshot(ProviderHealth.OutageWindow);
    Assert.Equal(1, snapshot.CommentLines);
    Assert.Equal(1, snapshot.StatusEvents);
    Assert.Equal(1, snapshot.OutputEvents);
    Assert.Equal(1, snapshot.OtherEvents);
    Assert.Equal(1, snapshot.TerminalEvents);
    Assert.Equal(0, snapshot.ModelUpdates);
    Assert.DoesNotContain("private", JsonSerializer.Serialize(snapshot));
  }

  [Fact]
  public void SlowStreamDeadlineMovesPastConsumerWorkWithoutRepeatingTheWarning() {
    var clock = new ManualProviderClock();
    using var read = new ProviderCancellation(Timeout.InfiniteTimeSpan, clock, default);
    using var transport = new ProviderCancellation(Timeout.InfiniteTimeSpan, clock, default);
    List<DateTimeOffset?> deadlines = [];
    List<string> stages = [];
    var progress = new InferenceStreamProgress(read, TimeSpan.FromMinutes(2), transportStop: transport, readClock: clock) {
      Activity = new(clock, null, deadlines.Add, (stage, _) => stages.Add(stage))
    };
    progress.RecordUpdate(modelProgress: false);
    progress.BeginRead();
    for (int beat = 0; beat < 5; beat++) {
      progress.BeginBodyRead();
      clock.Advance(TimeSpan.FromSeconds(30));
      progress.EndBodyRead();
    }
    progress.EndRead();
    progress.RecordUpdate(modelProgress: false);
    clock.Advance(TimeSpan.FromMinutes(1)); // Between SDK reads, outside the idle budget.
    progress.BeginRead();
    progress.BeginBodyRead();
    progress.EndBodyRead();
    progress.EndRead();
    Assert.Equal([DateTimeOffset.UnixEpoch.AddMinutes(10), DateTimeOffset.UnixEpoch.AddMinutes(11)], deadlines);
    Assert.Equal(["stream-slow"], stages);
  }

  [Theory]
  [InlineData("server_error", "Transient")]
  [InlineData("invalid_request_error", "Permanent")]
  [InlineData("insufficient_quota", "Quota")]
  public async Task BrokenStreamTailCannotChangeProviderRejection(string code, string kind) {
    string wire = Event("error", new { type = "error", sequence_number = 0, code, message = "original error" });
    using var handler = new ScriptedOpenAIHandler(wire) { FailAtEnd = true };
    using var http = new HttpClient(handler);
    var error = await Assert.ThrowsAsync<ProviderOperationException>(async () => {
      await foreach (var _ in new OpenAIInferenceClient(http).GetStreamingResponseAsync(
          State(), History(), Options(), default)) Assert.Fail("Rejected stream yielded output.");
    });
    Assert.Equal(kind, error.FailureKind.ToString());
    Assert.Contains("original error", error.Message, StringComparison.Ordinal);
    Assert.Equal(1, handler.StreamDisposals);
  }

  [Fact]
  public async Task FailedCleanupCannotRetryARejectedStream() {
    using var handler = new ScriptedOpenAIHandler(ResponseStream(terminal: "error")) { FailOnDispose = true };
    using var http = new HttpClient(handler);
    var error = await Assert.ThrowsAsync<ProviderOperationException>(async () => {
      await foreach (var update in new OpenAIInferenceClient(http).GetStreamingResponseAsync(
          State(), History(), Options(), default)) Assert.Null(update.FinishReason);
    });
    Assert.Equal(ProviderFailureKind.Permanent, error.FailureKind);
    Assert.Equal(1, handler.StreamDisposals);
  }

  [Fact]
  public async Task FailedResponseAfterPartialTextIsTransientAfterDrain() {
    string wire = Responses(terminal: "response.failed", text: "discarded", itemDone: false);
    using var handler = new ScriptedOpenAIHandler(wire);
    using var http = new HttpClient(handler);
    List<ChatResponseUpdate> updates = [];
    var error = await Assert.ThrowsAsync<ProviderOperationException>(async () => {
      await foreach (var update in new OpenAIInferenceClient(http).GetStreamingResponseAsync(
          State(), History(), Options(), default)) updates.Add(update);
    });
    Assert.Equal(ProviderFailureKind.Transient, error.FailureKind);
    Assert.Contains(updates.SelectMany(update => update.Contents).OfType<TextContent>(), text => text.Text == "discarded");
    Assert.All(updates, update => Assert.Null(update.FinishReason));
  }

  [Theory]
  [InlineData(LlmApi.OpenAIResponses)]
  [InlineData(LlmApi.OpenAIChatCompletions)]
  public async Task MissingTerminalIsTransientAndDoesNotReleaseCalls(LlmApi api) {
    string wire = api == LlmApi.OpenAIResponses ? Responses([Message, Call], null)
        : ChatCalls().Replace("data: [DONE]\n\n", "", StringComparison.Ordinal);
    if (api == LlmApi.OpenAIChatCompletions)
      wire = wire.Replace("\"finish_reason\":\"tool_calls\"", "\"finish_reason\":null", StringComparison.Ordinal);
    var error = await Rejected(wire, ProviderFailure.IncompleteResponse, State(api), Options(tools: true));
    Assert.Equal(ProviderFailureKind.Transient, error.FailureKind);
  }

  [Theory]
  [InlineData(LlmApi.OpenAIChatCompletions, false)]
  [InlineData(LlmApi.OpenAIChatCompletions, true)]
  [InlineData(LlmApi.OpenAIResponses, false)]
  [InlineData(LlmApi.OpenAIResponses, true)]
  [InlineData(LlmApi.OpenAIChatCompletions, false, true)]
  [InlineData(LlmApi.OpenAIChatCompletions, true, true)]
  public async Task NegativeTerminalBoundsTrailerReadAndWithholdsCalls(LlmApi api, bool cancel, bool embeddedError = false) {
    string wire = api == LlmApi.OpenAIResponses
        ? Responses([Message, Call], terminal: null) + Event("error", new { type = "error", sequence_number = 4, code = "server_error" })
        : ChatCalls(finish: "length").Replace("data: [DONE]\n\n", "", StringComparison.Ordinal);
    if (embeddedError) wire = ChatCalls().Replace("data: [DONE]", "data: {" + ChatError + "}");
    using var handler = new ScriptedOpenAIHandler(wire) { HoldAtEnd = true };
    using var http = new HttpClient(handler);
    using var stop = new CancellationTokenSource(TestTimeout);
    List<ChatResponseUpdate> observed = [];
    var clock = new ManualProviderClock();
    Task request = ReadAsync();
    await handler.ReachedEnd.Task.WaitAsync(TestTimeout);
    TimeSpan trailerDeadline = await clock.NextDelayAsync();
    if (cancel) {
      await stop.CancelAsync();
      await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
    } else {
      clock.Advance(trailerDeadline);
      var failure = await Assert.ThrowsAsync<ProviderOperationException>(() => request);
      var expected = api == LlmApi.OpenAIResponses ? ProviderFailure.ProviderUnavailable : ProviderFailure.IncompleteResponse;
      Assert.Equal(embeddedError ? ProviderFailure.InvalidProviderResponse : expected, failure.Failure);
    }
    Assert.Equal(TimeSpan.FromSeconds(1), trailerDeadline);
    Assert.Equal(1, handler.StreamDisposals);
    Assert.DoesNotContain(observed.SelectMany(update => update.Contents), content => content is FunctionCallContent);
    Assert.All(observed, update => Assert.Null(update.FinishReason));
    Assert.All(observed, update => Assert.Null(LlmProviderContext.GetResponse(update)));

    async Task ReadAsync() {
      await foreach (var update in new OpenAIInferenceClient(http, readClock: clock).GetStreamingResponseAsync(
          State(api), History(), Options(tools: true), stop.Token))
        observed.Add(update);
    }
  }

  [Theory]
  [InlineData(ProviderRoute.GitHubCopilot, true)]
  [InlineData(ProviderRoute.GitHubCopilot, false)]
  [InlineData(ProviderRoute.Custom, true)]
  public async Task CopilotChatReasoningSurvivesToolContinuation(ProviderRoute route, bool withSummary) {
    const string signature = "latest-signature+/=";
    string stream = (withSummary ? ChatChunk(new { reasoning_text = "Check ", reasoning_opaque = "old-signature" }) +
        ChatChunk(new { reasoning_text = "the result", reasoning_opaque = "" }) : "") +
        ChatCalls(finishDelta: new { reasoning_opaque = signature }).Replace("data: [DONE]",
            ChatChunk(new { reasoning_text = "", reasoning_opaque = "" }) + "data: [DONE]", StringComparison.Ordinal);
    var state = State(LlmApi.OpenAIChatCompletions, route);
    var options = Options(tools: true);
    options.ModelId = "gemini-4-neon";
    using var first = new ScriptedOpenAIHandler(stream);
    using var firstHttp = new HttpClient(first);
    List<ChatResponseUpdate> updates = [];
    await foreach (var update in new OpenAIInferenceClient(firstHttp).GetStreamingResponseAsync(
        state, History(), options, default)) updates.Add(update);

    bool copilot = route == ProviderRoute.GitHubCopilot;
    Assert.All(updates[..^1], update => Assert.Null(ProviderResponseWarning.GetWarning(update)));
    Assert.Equal(copilot ? null : new ProviderResponseWarning(LlmApi.OpenAIChatCompletions, ProviderResponseWarningLocation.ChatChoiceDelta),
        ProviderResponseWarning.GetWarning(updates[^1]));
    TextReasoningContent[] preview = updates.SelectMany(update => update.Contents).OfType<TextReasoningContent>().ToArray();
    Assert.Equal(copilot && withSummary ? ["Check ", "the result"] : [], preview.Select(part => part.Text));
    Assert.All(preview, part => Assert.Null(part.ProtectedData));
    var context = Assert.IsType<LlmProviderResponse>(LlmProviderContext.GetResponse(updates[^1]));
    var stored = JsonSerializer.Deserialize<LlmProviderResponse>(JsonSerializer.Serialize(context))!;
    ChatMessage assistant = LlmProviderContext.Restore(stored);
    var restored = assistant.Contents.OfType<TextReasoningContent>();
    if (copilot) {
      var reasoning = Assert.Single(restored);
      Assert.Equal(withSummary ? "Check the result" : "", reasoning.Text);
      Assert.Equal(signature, reasoning.ProtectedData);
    } else {
      Assert.Empty(restored);
    }
    var call = Assert.Single(assistant.Contents.OfType<FunctionCallContent>());
    var result = new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, "success")]);
    using var continuation = new ScriptedOpenAIHandler(ChatStream());
    using var continuationHttp = new HttpClient(continuation);
    var client = new OpenAIInferenceClient(continuationHttp);
    foreach (ProviderState target in new[] { state, state with { Generation = state.Generation + 1 } }) {
      await foreach (var _ in client.GetStreamingResponseAsync(target, [.. History(), assistant, result], options, default)) {
        // Drain the exchange before reading its request body.
      }
    }

    var requests = continuation.Requests;
    Assert.Equal(2, requests.Count);
    AssertReplay(requests[0], copilot);
    AssertReplay(requests[1], includeReasoning: false);

    void AssertReplay(ScriptedOpenAIRequest request, bool includeReasoning) {
      using var body = JsonDocument.Parse(request.Body);
      JsonElement messages = body.RootElement.GetProperty("messages");
      JsonElement historical = messages[1];
      Assert.Equal("assistant", historical.GetProperty("role").GetString());
      Assert.Equal(call.CallId, Assert.Single(historical.GetProperty("tool_calls").EnumerateArray()).GetProperty("id").GetString());
      Assert.Equal(call.CallId, messages[2].GetProperty("tool_call_id").GetString());
      Assert.Equal(includeReasoning, historical.TryGetProperty("reasoning_opaque", out JsonElement opaque));
      if (includeReasoning) Assert.Equal(signature, opaque.GetString());
      Assert.Equal(includeReasoning && withSummary, historical.TryGetProperty("reasoning_text", out JsonElement text));
      if (includeReasoning && withSummary) Assert.Equal("Check the result", text.GetString());
    }
  }

  [Theory]
  [InlineData("\"future\":{\"detail\":\"lost\"},", "", ProviderResponseWarningLocation.ChatToolCall)]
  [InlineData("", "\"future\":[1],", ProviderResponseWarningLocation.ChatToolCallFunction)]
  [InlineData("\"empty\":null,\"emptyObject\":{},", "\"empty\":\"\",\"emptyArray\":[],", null)]
  public async Task ChatToolWarningsDoNotInspectArguments(string callFields, string functionFields, ProviderResponseWarningLocation? expected) {
    const string arguments = """{"key":"abc","future":{"retained":true}}""";
    string wire = ChatCalls(arguments: arguments, reasoning: true)
        .Replace("\"index\":0,\"id\":", callFields + "\"index\":0,\"id\":", StringComparison.Ordinal)
        .Replace("\"function\":{\"name\":", "\"function\":{" + functionFields + "\"name\":", StringComparison.Ordinal);
    var updates = await ReadChat(wire, Options(tools: true));

    Assert.All(updates[..^1], update => Assert.Null(ProviderResponseWarning.GetWarning(update)));
    ChatResponseUpdate final = updates[^1];
    Assert.Equal(expected is { } location ? new ProviderResponseWarning(LlmApi.OpenAIChatCompletions, location) : null,
        ProviderResponseWarning.GetWarning(final));
    Assert.Equal(ChatFinishReason.ToolCalls, final.FinishReason);
    var call = Assert.IsType<FunctionCallContent>(Assert.Single(final.Contents));
    Assert.True(Assert.IsType<JsonElement>(call.Arguments!["future"]).GetProperty("retained").GetBoolean());
    Assert.Equal("chatcmpl_fixture", final.ResponseId);
    Assert.NotNull(LlmProviderContext.GetResponse(final));
  }

  [Fact]
  public async Task RepeatedChatDiscardedFieldsOnlyReportFirstLocationAtCompletion() {
    string wire = ChatChunk(new { content = "hello", future = false }) +
        ChatCalls(finishDelta: new { future = "lost" })
            .Replace("\"index\":0,\"id\":", "\"future\":\"also lost\",\"index\":0,\"id\":", StringComparison.Ordinal);
    var updates = await ReadChat(wire, Options(tools: true));

    Assert.All(updates[..^1], update => Assert.Null(ProviderResponseWarning.GetWarning(update)));
    Assert.Equal(new ProviderResponseWarning(LlmApi.OpenAIChatCompletions, ProviderResponseWarningLocation.ChatChoiceDelta),
        ProviderResponseWarning.GetWarning(updates[^1]));
  }

  [Fact]
  public async Task ChatCompletionsRetainsSixteenMiBMessageBeforeStorageFraming() {
    // Measure the SDK's native message overhead with one ASCII character.
    var sample = await ReadChat(ChatText("x"), Options());
    using var envelope = JsonDocument.Parse(LlmProviderContext.GetResponse(sample[^1])!.Json);
    int overhead = envelope.RootElement.GetProperty("message").GetRawText().Length - 1;
    string text = new('x', 16 * 1024 * 1024 - overhead);
    var updates = await ReadChat(ChatText(text), Options());
    var response = Assert.IsType<LlmProviderResponse>(LlmProviderContext.GetResponse(updates[^1]));
    Assert.Equal(text, LlmProviderContext.Replay(response).Text);
  }

  [Fact]
  public async Task ChatCompletionsRejectsStreamedTextOverSixteenMiB() =>
      await Rejected(ChatText(new string('x', 16 * 1024 * 1024 + 1)), ProviderFailure.InvalidProviderResponse,
          State(LlmApi.OpenAIChatCompletions), reason: "streamed content size limit exceeded");

  private const string ChatUsage = "data: {\"id\":\"chatcmpl_fixture\",\"model\":\"fixture-model\",\"choices\":[],\"usage\":{\"total_tokens\":11}}\n\n";
  private const string ChatError = "\"error\":{\"message\":\"synthetic-private\",\"code\":\"server_error\"}";

  [Fact]
  public async Task ChatRejectsOversizedChoiceEvenWhenVisibleOutputIsSmall() {
    var wire = ChatChunk(new { content = "hi", padding = new string('x', LlmProviderContext.MaximumEnvelopeBytes) }, "stop");
    await Rejected(wire, ProviderFailure.InvalidProviderResponse, State(LlmApi.OpenAIChatCompletions),
        reason: "chat choice size limit exceeded");
  }

  [Theory]
  [InlineData("first", false)]
  [InlineData("after-text", false)]
  [InlineData("then-stop", true)]
  [InlineData("foreign", null)]
  [InlineData("anonymous", null)]
  public async Task ChatErrorRetainsOnlyMatchingUsageAndRequiresFinishForFinalCounts(string scenario, bool? final) {
    string error = ChatChunk(new { }).Replace("\"choices\"", ChatError + ",\"choices\"");
    string wire = scenario switch {
      "first" => error + ChatUsage,
      "after-text" => ChatChunk(new { content = "partial" }) + error + ChatUsage,
      "then-stop" => error + ChatChunk(new { }, "stop") + ChatUsage,
      "foreign" => error + ChatUsage.Replace("chatcmpl_fixture", "other"),
      "anonymous" => "data: {" + ChatError + "}\n\ndata: {\"choices\":[],\"usage\":{\"total_tokens\":11}}\n\n",
      _ => throw new ArgumentOutOfRangeException(nameof(scenario))
    };
    using var handler = new ScriptedOpenAIHandler(wire);
    using var http = new HttpClient(handler);
    List<ChatResponseUpdate> updates = [];
    var failure = await Assert.ThrowsAsync<ProviderOperationException>(async () => {
      await foreach (var update in new OpenAIInferenceClient(http).GetStreamingResponseAsync(
          State(LlmApi.OpenAIChatCompletions), History(), Options(), default)) updates.Add(update);
    });
    Assert.Equal(ProviderFailure.InvalidProviderResponse, failure.Failure);
    var reports = updates.Select(UsageReport.Read).OfType<UsageReport>();
    if (final is null) Assert.Empty(reports);
    else Assert.Equal(new UsageReport(true, final.Value), Assert.Single(reports));
  }

  [Theory]
  [InlineData("before", 11)]
  [InlineData("before-combined", 11)]
  [InlineData("after", 11)]
  [InlineData("event", 11)]
  [InlineData("empty", 11)]
  [InlineData("finish", 11)]
  [InlineData("usage", null)]
  [InlineData("null-choices", null)]
  [InlineData("object-choices", null)]
  [InlineData("null-choice", null)]
  [InlineData("late", 11)]
  [InlineData("id", null)]
  [InlineData("model", null)]
  [InlineData("duplicate", 11)]
  [InlineData("conflict", 11)]
  [InlineData("length-foreign", null)]
  [InlineData("length-provisional", 11)]
  [InlineData("length-replaced", 50)]
  [InlineData("native-error", 11)]
  [InlineData("choice-error", 11)]
  [InlineData("delta-error", 11)]
  [InlineData("after-foreign", null)]
  [InlineData("error-finish", null)] // The pinned SDK rejects the unknown enum before yielding that frame.
  [InlineData("filtered", 11)]
  [InlineData("choice-index", null)]
  public async Task RejectedChatNeverReleasesCallsOrForeignUsage(string scenario, int? total) {
    string error = "data: {" + ChatError + "}\n\n";
    string finish = ChatChunk(new { }, "tool_calls");
    string foreign = ChatUsage.Replace("chatcmpl_fixture", "other");
    string limited = ChatChunk(new { }, "length").Replace("\"choices\"", "\"usage\":{\"total_tokens\":11},\"choices\"");
    string tail = scenario switch {
      "before" => error + finish + ChatUsage,
      "before-combined" => error + finish.Replace("\"choices\"", "\"usage\":{\"total_tokens\":11},\"choices\""),
      "after" => finish + error + ChatUsage,
      "event" => finish + "event: error\n" + error + ChatUsage,
      "empty" => finish + error.Replace("{\"error\"", "{\"choices\":[],\"error\"") + ChatUsage,
      "finish" => finish.Replace("\"choices\"", ChatError + ",\"choices\"") + ChatUsage,
      "usage" => finish + ChatUsage.Replace("\"choices\"", ChatError + ",\"choices\""),
      "null-choices" => finish + ChatUsage.Replace("\"choices\":[]", "\"choices\":null"),
      "object-choices" => finish + ChatUsage.Replace("\"choices\":[]", "\"choices\":{}"),
      "null-choice" => finish + ChatUsage.Replace("\"choices\":[]", "\"choices\":[null]"),
      "late" => finish + ChatUsage + error,
      "choice-error" => finish.Replace("\"index\"", ChatError + ",\"index\"") + ChatUsage,
      "delta-error" => finish.Replace("{}", "{" + ChatError + "}") + ChatUsage,
      "after-foreign" => finish + error + foreign,
      "error-finish" => ChatChunk(new { }, "error") + ChatUsage,
      "filtered" => ChatChunk(new { }, "content_filter") + ChatUsage,
      "choice-index" => finish.Replace("\"index\":0", "\"index\":1") + ChatUsage,
      "id" => finish + foreign,
      "model" => finish + ChatUsage.Replace("fixture-model", "other"),
      "duplicate" => finish + ChatUsage + ChatUsage,
      "conflict" => finish + ChatUsage + ChatUsage.Replace("11", "50"),
      "length-foreign" => ChatChunk(new { }, "length") + foreign,
      "length-provisional" => limited + foreign.Replace("11", "50"),
      "length-replaced" => limited + ChatUsage.Replace("11", "50"),
      _ => finish.Replace("\"index\"", "\"native_finish_reason\":\"error\",\"index\"") + ChatUsage
    };
    using var handler = new ScriptedOpenAIHandler(ChatCalls().Replace(finish, tail));
    using var http = new HttpClient(handler);
    List<ChatResponseUpdate> updates = [];
    var failure = await Assert.ThrowsAsync<ProviderOperationException>(async () => {
      await foreach (var update in new OpenAIInferenceClient(http).GetStreamingResponseAsync(
          State(LlmApi.OpenAIChatCompletions), History(), Options(tools: true), default)) updates.Add(update);
    });
    Assert.DoesNotContain("synthetic-private", failure.ToString());
    Assert.All(updates, update => Assert.Null(update.FinishReason));
    var contents = updates.SelectMany(update => update.Contents);
    Assert.Empty(contents.OfType<FunctionCallContent>());
    Assert.Equal(total is null ? [] : new long?[] { total }, contents.OfType<UsageContent>().Select(item => item.Details.TotalTokenCount));
  }

  private static ProviderState OpenRouterState(bool keyed = true) {
    var state = State(LlmApi.OpenAIChatCompletions);
    return state with {
      Connection = state.Connection with {
        Endpoint = new Uri("https://openrouter.ai/api/v1/"),
        Authentication = keyed ? AuthenticationMethod.ApiKey : AuthenticationMethod.None
      },
      Credentials = keyed ? new("synthetic-key", null, null, null, null, []) : null
    };
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task OpenRouterMayRepeatTheFinishWithEmptyAccountingDelta(bool tools) {
    string reason = tools ? "tool_calls" : "stop";
    string finish = ChatChunk(new { }, reason).Replace("\"index\"", "\"native_finish_reason\":\"end_turn\",\"index\"");
    string trailer = finish.Replace("\"choices\"", "\"usage\":{\"total_tokens\":11},\"choices\"")
        .Replace("\"delta\":{}", "\"delta\":{\"role\":\"assistant\",\"content\":\"\"}");
    string wire = (tools ? ChatCalls() : ChatChunk(new { content = "hi" }) + ChatChunk(new { }, reason))
        .Replace(ChatChunk(new { }, reason), finish + trailer);
    await Rejected(wire, ProviderFailure.InvalidProviderResponse, State(LlmApi.OpenAIChatCompletions), Options(tools));
    await Rejected(wire, ProviderFailure.InvalidProviderResponse, OpenRouterState(keyed: false), Options(tools));
    var state = OpenRouterState();
    using var handler = new ScriptedOpenAIHandler(wire);
    using var http = new HttpClient(handler);
    var updates = await new OpenAIInferenceClient(http).GetStreamingResponseAsync(state, History(), Options(tools), default).ToListAsync();
    Assert.Equal(tools ? ChatFinishReason.ToolCalls : ChatFinishReason.Stop, updates[^1].FinishReason);
    Assert.Equal(11, Assert.Single(updates.SelectMany(update => update.Contents).OfType<UsageContent>()).Details.TotalTokenCount);
  }

  [Theory]
  [InlineData("end_turn", "unrelated")]
  [InlineData("tool_calls", "stop")]
  [InlineData("chatcmpl_fixture", "wrong")]
  [InlineData("fixture-model", "other")]
  [InlineData("\"content\":\"\"", "\"content\":\"late\"")]
  [InlineData("\"content\":\"\"", "\"reasoning\":\"late\"")]
  public async Task OpenRouterRejectsConflictingAccountingTrailers(string original, string replacement) {
    string finish = ChatChunk(new { content = "" }, "tool_calls")
        .Replace("\"index\"", "\"native_finish_reason\":\"end_turn\",\"index\"");
    string trailer = finish.Replace("\"choices\"", "\"usage\":{\"total_tokens\":11},\"choices\"");
    string wire = ChatCalls().Replace(ChatChunk(new { }, "tool_calls"), finish + trailer.Replace(original, replacement));
    await Rejected(wire, ProviderFailure.InvalidProviderResponse, OpenRouterState(), Options(tools: true));
  }

  [Fact]
  public async Task BenignChatMetadataAndAbsentOptionalContentDoNotWarn() {
    string wire = ChatChunk(new { role = "assistant", content = "hello", future = Array.Empty<int>(), reasoning_opaque = "" })
        .Replace("\"choices\":", "\"system_fingerprint\":\"fixture\",\"choices\":", StringComparison.Ordinal)
        .Replace("\"delta\":", "\"logprobs\":{\"content\":[]},\"delta\":", StringComparison.Ordinal) +
        ChatChunk(new { audio = (object?)null, future = (object?)null }, "stop") + "data: [DONE]\n\n";
    var updates = await ReadChat(wire, Options());

    Assert.All(updates, update => Assert.Null(ProviderResponseWarning.GetWarning(update)));
    Assert.Equal(ChatFinishReason.Stop, updates[^1].FinishReason);
  }

  [Theory]
  [InlineData("missing", ProviderFailure.IncompleteResponse)]
  [InlineData("length", ProviderFailure.IncompleteResponse)]
  [InlineData("duplicate", ProviderFailure.InvalidProviderResponse)]
  public async Task FailedChatExchangesNeverPublishPendingWarnings(string variant, ProviderFailure failure) {
    string wire = ChatChunk(new { content = "hello", future = "lost" }) + (variant switch {
      "length" => ChatChunk(new { }, "length"),
      "duplicate" => ChatChunk(new { }, "stop") + ChatChunk(new { }, "stop"),
      _ => ""
    }) + "data: [DONE]\n\n";
    await Rejected(wire, failure, State(LlmApi.OpenAIChatCompletions));
  }

  private static async Task<List<ChatResponseUpdate>> ReadChat(string wire, ChatOptions options, ProviderState? state = null) {
    using var handler = new ScriptedOpenAIHandler(wire);
    using var http = new HttpClient(handler);
    List<ChatResponseUpdate> updates = [];
    await foreach (var update in new OpenAIInferenceClient(http).GetStreamingResponseAsync(
        state ?? State(LlmApi.OpenAIChatCompletions), History(), options, default)) updates.Add(update);
    return updates;
  }

  [Theory]
  [InlineData("same", "same", "same")]
  [InlineData("preferred", "ignored", "preferred")]
  [InlineData("", "fallback", "fallback")]
  [InlineData(null, "fallback", "fallback")]
  [InlineData(" ", "ignored", " ")]
  [InlineData("", "", null)]
  public async Task ChatSelectsOneReasoningFragmentAlongsideVisibleText(string? standard, string? alias, string? expected) {
    string wire = ChatChunk(new { reasoning_content = standard, reasoning = alias, content = "answer" }, "stop") + "data: [DONE]\n\n";
    var updates = await ReadChat(wire, Options());
    Assert.Equal("answer", string.Concat(updates.Select(update => update.Text)));
    Assert.Equal(expected is null ? [] : new[] { expected },
        updates.SelectMany(update => update.Contents).OfType<TextReasoningContent>().Select(part => part.Text));
  }

  [Theory]
  [InlineData(AuthenticationMethod.None, "reasoning")]
  [InlineData(AuthenticationMethod.ApiKey, "reasoning_content")]
  [InlineData(AuthenticationMethod.OAuth, "reasoning_content")]
  public async Task ChatReplaysMixedReasoningOnceAcrossToolCalls(AuthenticationMethod authentication, string replayField) {
    var state = State(LlmApi.OpenAIChatCompletions);
    if (authentication != AuthenticationMethod.None) {
      var route = authentication == AuthenticationMethod.OAuth ? ProviderRoute.OpenCodeGo : ProviderRoute.Custom;
      state = state with {
        Connection = new(state.Connection.Id, "Go", route, state.Connection.Api, OpenCodeGoRequest.InferenceEndpoint, authentication),
        Credentials = new("synthetic-key", "synthetic-token", null, null, null, [])
      };
    }
    string wire = ChatChunk(new { reasoning = "Check" }) + ChatChunk(new { reasoning_content = " " }) +
        ChatChunk(new { reasoning = "ignored", reasoning_content = "this" }) + ChatCalls();
    var options = Options(tools: true);
    var updates = await ReadChat(wire, options, state);
    var response = Assert.IsType<LlmProviderResponse>(LlmProviderContext.GetResponse(updates[^1]));
    using var stored = JsonDocument.Parse(response.Json);
    AssertReasoning(stored.RootElement.GetProperty("message"));

    // Earlier Go histories stored the incoming alias verbatim.
    if (authentication == AuthenticationMethod.ApiKey)
      response = response with { Json = response.Json.Replace("\"reasoning_content\"", "\"reasoning\"", StringComparison.Ordinal) };
    ChatMessage assistant = LlmProviderContext.Restore(response);
    var call = Assert.Single(assistant.Contents.OfType<FunctionCallContent>());
    var result = new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, "success")]);
    using var handler = new ScriptedOpenAIHandler(ChatStream());
    using var http = new HttpClient(handler);
    await new OpenAIInferenceClient(http).GetStreamingResponseAsync(
        state, [.. History(), assistant, result], options, default).LastAsync();
    using var body = JsonDocument.Parse(Assert.Single(handler.Requests).Body);
    JsonElement messages = body.RootElement.GetProperty("messages");
    AssertReasoning(messages[1]);
    Assert.Equal(call.CallId, messages[2].GetProperty("tool_call_id").GetString());

    void AssertReasoning(JsonElement message) {
      var field = Assert.Single(message.EnumerateObject(), p => p.Name is "reasoning_content" or "reasoning" or "reasoning_text");
      Assert.Equal(replayField, field.Name);
      Assert.Equal("Check this", field.Value.GetString());
    }
  }

  [Fact]
  public async Task CopilotPicksOneTextAliasPerUpdateWithoutLosingTheSignature() {
    string wire = ChatChunk(new { reasoning_content = "a", reasoning = "ignored", reasoning_text = "ignored" }) +
        ChatChunk(new { reasoning = "b", reasoning_text = "ignored" }) +
        ChatChunk(new { reasoning_text = "c", reasoning_opaque = "signature" }) + ChatCalls();
    var updates = await ReadChat(wire, Options(tools: true), State(LlmApi.OpenAIChatCompletions, ProviderRoute.GitHubCopilot));
    var response = Assert.IsType<LlmProviderResponse>(LlmProviderContext.GetResponse(updates[^1]));
    var reasoning = Assert.Single(LlmProviderContext.Restore(response).Contents.OfType<TextReasoningContent>());
    Assert.Equal("abc", reasoning.Text);
    Assert.Equal("signature", reasoning.ProtectedData);
  }

  [Theory]
  [InlineData("reasoning_text")]
  [InlineData("reasoning_opaque")]
  public async Task MalformedCopilotReasoningCannotAuthorizeCalls(string field) =>
      await Rejected(ChatCalls(finishDelta: new Dictionary<string, int> { [field] = 42 }), ProviderFailure.InvalidProviderResponse,
          State(LlmApi.OpenAIChatCompletions, ProviderRoute.GitHubCopilot), Options(tools: true));

  [Fact]
  public async Task CopilotOpaqueReasoningAfterFinishCannotAuthorizeCalls() =>
      await Rejected(ChatCalls().Replace("data: [DONE]", ChatChunk(new { reasoning_opaque = "too-late" }) + "data: [DONE]",
          StringComparison.Ordinal), ProviderFailure.InvalidProviderResponse,
          State(LlmApi.OpenAIChatCompletions, ProviderRoute.GitHubCopilot), Options(tools: true), "chat content after finish");

  [Theory]
  [InlineData("\"reasoning\":42")]
  [InlineData("\"reasoning_content\":42")]
  [InlineData("\"reasoning\":42,\"reasoning_content\":\"thought\"")]
  [InlineData("\"reasoning\":\"thought\",\"reasoning_content\":42")]
  public async Task MalformedReasoningCannotAuthorizeCalls(string replacement) =>
      await Rejected(ChatCalls(reasoning: true).Replace(
          "\"reasoning_content\":\"thought\"", replacement, StringComparison.Ordinal),
          ProviderFailure.InvalidProviderResponse, State(LlmApi.OpenAIChatCompletions), Options(tools: true));

  [Theory]
  [InlineData(HttpStatusCode.Unauthorized, ProviderFailure.AuthenticationRequired)]
  [InlineData(HttpStatusCode.Forbidden, ProviderFailure.PlanAccessDenied)]
  [InlineData(HttpStatusCode.InternalServerError, ProviderFailure.ProviderUnavailable)]
  [InlineData(HttpStatusCode.BadRequest, ProviderFailure.ProviderUnavailable)]
  [InlineData(HttpStatusCode.BadRequest, ProviderFailure.ProviderUnavailable, null, "context_length_exceeded private-token")]
  [InlineData(HttpStatusCode.BadRequest, ProviderFailure.ProviderUnavailable, "invalid_request_error", "context_length_exceeded private-token")]
  [InlineData(HttpStatusCode.BadRequest, ProviderFailure.ContextWindowExceeded, "context_length_exceeded")]
  public async Task HttpErrorsUseStatusAndExplicitCodesWithoutRetrying(HttpStatusCode status, ProviderFailure failure,
      string? code = null, string message = "private-token") {
    string body = code is null ? JsonSerializer.Serialize(new { error = new { message } })
        : JsonSerializer.Serialize(new { error = new { code, message } });
    using var handler = new ScriptedOpenAIHandler(body, "application/json", status);
    using var http = new HttpClient(handler);

    var error = await Assert.ThrowsAsync<ProviderOperationException>(async () => {
      await foreach (var update in new OpenAIInferenceClient(http).GetStreamingResponseAsync(
          State(), History(), Options(), default))
        Assert.Fail($"HTTP failure yielded content: {update}");
    });

    Assert.Equal(failure, error.Failure);
    Assert.StartsWith($"{failure} (HTTP {(int)status})", error.Message);
    Assert.Contains("private-token", error.Message); // Provider text is retained; credential redaction has separate coverage.
    Assert.Equal(status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden, error.ModelUnavailableBeforeOutput);
    Assert.Null(error.InnerException);
    Assert.Single(handler.Requests);
  }

  [Theory]
  [InlineData(true, "[", "MissingArguments", "missing function call arguments")]
  [InlineData(true, "[]", "MissingArguments", "missing function call arguments")]
  [InlineData(false, "[]", "ArgumentsNotObject", "function call arguments are not an object")]
  [InlineData(false, "[", "InvalidArgumentsJson", null)]
  public async Task ResponsesReportsOnlyTheArgumentDecisionReached(bool itemDone, string arguments,
      string rejection, string? reason) {
    string item = JsonSerializer.Serialize(new {
      type = "function_call", id = "fc_private", status = "completed", call_id = "call_private", name = "lookup", arguments
    });
    List<ProviderDiagnostic> diagnostics = [];
    var error = await Rejected(Responses([Message, item], itemDone: itemDone), ProviderFailure.InvalidProviderResponse,
        options: Options(tools: true), reason: reason, diagnose: diagnostics.Add);
    if (reason is null)
      Assert.Equal("InvalidProviderResponse (JsonReaderException)", error.Message);
    ProviderDiagnostic entry = Assert.Single(diagnostics);
    Assert.Equal(rejection, entry.ArgumentRejection.ToString());
    Assert.DoesNotContain("private", JsonSerializer.Serialize(entry), StringComparison.Ordinal);
  }

  [Fact]
  public async Task ChatMissingArgumentsIsNotAResponsesRejection() {
    List<ProviderDiagnostic> diagnostics = [];
    string wire = ChatChunk(new { reasoning_content = "preferred", reasoning = "ignored" }) + ChatCalls(arguments: "[");
    await Rejected(wire, ProviderFailure.InvalidProviderResponse,
        State(LlmApi.OpenAIChatCompletions), Options(tools: true), "missing function call arguments", diagnostics.Add);
    Assert.Null(Assert.Single(diagnostics).ArgumentRejection);
  }

  [Fact]
  public async Task ConnectionFailureReportsNoHttpResponseAndSafeCause() {
    using var http = new HttpClient(new DroppedConnection());
    List<ProviderDiagnostic> diagnostics = [];
    var inference = new OpenAIInferenceClient(http, diagnose: diagnostics.Add);
    ProviderState state = State();
    var error = await Assert.ThrowsAsync<ProviderOperationException>(async () => {
      await foreach (var _ in inference.GetStreamingResponseAsync(state, History(), Options(), default))
        Assert.Fail("Unexpected model response.");
    });

    Assert.Equal("ProviderUnavailable: No HTTP response received from the provider.", error.Message);
    Assert.Null(error.InnerException);
    var diagnostic = Assert.Single(diagnostics);
    Assert.Equal("https", diagnostic.Transport);
    Assert.Equal("response-headers", diagnostic.Stage);
    Assert.Null(diagnostic.HttpStatus);
    Assert.Equal("ConnectionError", diagnostic.HttpRequestError);
    Assert.Equal("ConnectionReset", diagnostic.SocketError);
    Assert.DoesNotContain("fixture-secret", JsonSerializer.Serialize(diagnostic), StringComparison.Ordinal);
  }

  [Fact]
  public async Task WebSocketHandshakeFailureRecordsFallbackAndHttpRejectionSeparately() {
    var state = new ProviderState(new(Guid.NewGuid(), "ChatGPT", ProviderRoute.ChatGpt, LlmApi.OpenAIResponses,
        new Uri("https://api.openai.com/v1/"), AuthenticationMethod.OAuth),
        1, 1, null, new(null, "fixture-token", null, null, null, []), false, null);
    using var run = new ResponsesSocketRun();
    var options = Options();
    Guid session = Guid.NewGuid();
    options.AdditionalProperties = new() {
      [ModelConversation.SessionIdProperty] = session,
      [ResponsesSocketRun.PropertyName] = run
    };
    using var handler = new ScriptedOpenAIHandler("{}", "application/json", HttpStatusCode.ServiceUnavailable);
    using var http = new HttpClient(handler);
    List<ProviderDiagnostic> diagnostics = [];
    var inference = new OpenAIInferenceClient(http, connectSocket: (_, _, _) =>
        Task.FromException<WebSocket>(new WebSocketException(WebSocketError.NotAWebSocket)), diagnose: diagnostics.Add);
    await Assert.ThrowsAsync<ProviderOperationException>(async () => {
      await foreach (var _ in inference.GetStreamingResponseAsync(state, History(), options, default))
        Assert.Fail("Unexpected model response.");
    });

    Assert.Collection(diagnostics,
        fallback => {
          Assert.Equal(session, fallback.SessionId);
          Assert.Equal("websocket", fallback.Transport);
          Assert.Equal("handshake-fallback", fallback.Stage);
          Assert.Equal("NotAWebSocket", fallback.WebSocketError);
        },
        rejection => {
          Assert.Equal(session, rejection.SessionId);
          Assert.Equal("https", rejection.Transport);
          Assert.Equal(503, rejection.HttpStatus);
        });
    Assert.Single(handler.Requests);
  }

  private sealed class DroppedConnection : HttpMessageHandler {
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromException<HttpResponseMessage>(new HttpRequestException(HttpRequestError.ConnectionError, "fixture-secret",
            new SocketException((int)SocketError.ConnectionReset)));
  }

  private static async Task<ProviderOperationException> Rejected(string wire, ProviderFailure failure, ProviderState? state = null,
      ChatOptions? options = null, string? reason = null, Action<ProviderDiagnostic>? diagnose = null, string? expectedText = null) {
    using var handler = new ScriptedOpenAIHandler(wire);
    using var http = new HttpClient(handler);
    List<ChatResponseUpdate> observed = [];

    var error = await Assert.ThrowsAsync<ProviderOperationException>(async () => {
      await foreach (var update in new OpenAIInferenceClient(http, diagnose: diagnose).GetStreamingResponseAsync(
          state ?? State(), History(), options ?? Options(), default))
        observed.Add(update);
    });

    Assert.Equal(failure, error.Failure);
    if (expectedText is not null) Assert.Equal(expectedText, string.Concat(observed.Select(update => update.Text)));
    if (reason is not null) {
      Assert.Equal(reason, error.Reason);
      Assert.Equal($"{failure}: {reason}", error.Message);
    }
    Assert.DoesNotContain(observed.SelectMany(update => update.Contents), content => content is FunctionCallContent);
    Assert.All(observed, update => Assert.Null(update.FinishReason));
    Assert.All(observed, update => Assert.Null(LlmProviderContext.GetResponse(update)));
    Assert.All(observed, update => Assert.Null(ProviderResponseWarning.GetWarning(update)));
    return error;
  }

  private static ChatOptions Options(bool tools = false) => new() {
    ModelId = "fixture-model",
    Tools = tools ? [AIFunctionFactory.Create((string key) => key, name: "lookup")] : null
  };

  private static ChatMessage[] History() => [new(ChatRole.User, "hello")];

  private static ProviderState State(LlmApi api = LlmApi.OpenAIResponses, ProviderRoute route = ProviderRoute.Custom) => new(
      new(Guid.NewGuid(), "Fixture", route, api,
          route == ProviderRoute.ChatGpt ? new Uri("https://api.openai.com/v1/") : new Uri("https://fixture.invalid/prefix/v1"),
          AuthenticationMethod.None),
      7, 2, null, null, false, null);
}

#pragma warning restore MEAI001
