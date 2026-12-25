using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using SkiaSharp;
using Urd.Backend.Tests.Support;
using Urd.Core.Compaction;
using Urd.Core.Context;
using Urd.Core.Execution;
using Urd.Core.Preferences;
using Urd.Core.Providers;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.Tools;
using Urd.Core.Usage;
using Xunit;
using static Urd.Backend.Tests.Support.TestAsync;

#pragma warning disable MEAI001

namespace Urd.Backend.Tests.Execution;

public sealed class ProviderSessionExecutionTests {
  private const string ToolOutputText = "lookup result text";
  private const string ToolDetailsMarker = "PRIVATE_TOOL_DETAILS";
  private const string ImageOmissionLabel = "[Images omitted because the current model does not support images.]";

  private static async Task<ProviderConnection> SignInChatGptAsync(ProviderManager manager, FakeOpenAIIdentity identity) {
    ProviderConnection connection = await manager.AddChatGptAsync("Synthetic ChatGPT");
    ProviderSignIn signIn = await manager.BeginSignInAsync(connection.Id);
    Assert.Equal(ProviderSignInStatus.Pending, signIn.Status);
    Uri callback = new(await identity.AuthorizeAsync(signIn.AuthorizationUrl!));
    await manager.CompleteSignInAsync(FakeOpenAIIdentity.Parse(callback.Query)["state"], callback.AbsoluteUri).WaitAsync(TestTimeout);
    return connection;
  }

  [Theory]
  [InlineData(LlmApi.OpenAIResponses, false)]
  [InlineData(LlmApi.OpenAIChatCompletions, true)]
  [InlineData(LlmApi.OpenAIChatCompletions, false, true)]
  public async Task ManagedToolLoopPersistsNativeContextAndReplaysItAfterReopening(LlmApi api, bool background, bool copilot = false) {
    using var database = new TemporaryDatabase();
    using var timeout = new CancellationTokenSource(TestTimeout);
    TaskCompletionSource release = Signal();
    bool omitCallItemDone = api == LlmApi.OpenAIResponses && !background;
    string stream = copilot ? ProviderModelStreams.ChatChunk(new { reasoning_text = "thought" }) +
        ProviderModelStreams.ChatCalls(finishDelta: new { reasoning_opaque = "private-reasoning" })
        : ToolResponse(api, background, correction: api == LlmApi.OpenAIResponses, omitCallItemDone: omitCallItemDone);
    using var first = new ScriptedOpenAIHandler(stream) { ReadGate = DraftGate(api, stream, release.Task) };
    using var done = new ScriptedOpenAIHandler(api == LlmApi.OpenAIResponses
        ? ProviderModelStreams.Responses([ProviderModelStreams.Message.Replace("hello", "done")], text: "done")
            .Replace("msg_fixture", "msg_done").Replace("resp_fixture", "resp_done")
        : OpenAIStreams.ChatStream().Replace("hello", "done").Replace("chatcmpl_fixture", "chatcmpl_done"));
    using var firstTransport = new HttpMessageInvoker(first, disposeHandler: false);
    using var doneTransport = new HttpMessageInvoker(done, disposeHandler: false);
    int providerCalls = 0, effects = 0;
    byte[] imageBytes = TinyPng();
    var lookup = new TestAgentTool("lookup", (arguments, context, cancellation) => {
      Assert.Equal("abc", arguments.GetProperty("key").GetString());
      Assert.False(arguments.TryGetProperty("background", out _));
      Assert.False(cancellation.IsCancellationRequested);
      Assert.True(context.ModelAcceptsImages);
      Assert.Equal(1, first.StreamDisposals);
      StoredRequest request = Assert.Single(StoredExecutions.ReadRequests(database));
      Assert.Equal(ExecutionOutcome.Completed, request.Outcome);
      var providerContext = Assert.Single(ReadProviderResponses(database));
      Assert.Equal(request.RequestId, providerContext.Key);
      Assert.Equal(api, providerContext.Value.Scope.Api);
      Assert.Equal("fixture-model", providerContext.Value.Scope.ModelId);
      ChatMessage restored = LlmProviderContext.Restore(providerContext.Value);
      Assert.Equal("hello", restored.Text);
      var reasoning = Assert.Single(restored.Contents.OfType<TextReasoningContent>());
      Assert.Equal("thought", reasoning.Text);
      Assert.Equal(api == LlmApi.OpenAIResponses || copilot ? "private-reasoning" : null, reasoning.ProtectedData);
      Assert.Equal("call_fixture", Assert.Single(restored.Contents.OfType<FunctionCallContent>()).CallId);
      StoredTool tool = Assert.Single(StoredTools.Read(database));
      Assert.Equal(request.RequestId, tool.RequestId);
      Assert.True(tool.Started);
      Assert.Null(tool.ResultJson);
      Interlocked.Increment(ref effects);
      return Task.FromResult(new ToolOutput(ToolOutputText, [new DataContent(imageBytes, "image/png")],
          JsonSerializer.SerializeToElement(new { privateMarker = ToolDetailsMarker })));
    });
    var initialHandler = new ControlledProviderHandler(Respond);
    Guid sessionId, connectionId;
    string storedResult;
    Dictionary<Guid, LlmProviderResponse> initialContexts;
    string[] startingInstructions;
    await using (var fixture = new ManagedSession(database, initialHandler)) {
      await fixture.OpenAsync(api, new ToolCatalog([lookup]), copilot: copilot);
      sessionId = fixture.Session.Id;
      connectionId = fixture.Connection.Id;
      var changes = Channel.CreateUnbounded<ToolDraftUpdate>();
      using var watcher = await WatchDrafts(fixture.Session, changes, timeout.Token);
      var selection = new LlmSelection(fixture.Connection, "fixture-model", null, ModelFamily.Other, true,
          ModelApi: copilot ? api : null);
      UserMessageReceipt receipt = await fixture.Session.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, "go", selection));
      ToolDraftUpdate draft;
      try {
        draft = await AssertDraftAsync(api == LlmApi.OpenAIResponses ? "drafting" : "drafted", background,
            receipt, changes, fixture.Session, timeout.Token, correction: api == LlmApi.OpenAIResponses);
        Assert.Equal(0, effects);
      } finally {
        release.TrySetResult();
      }
      Assert.Equal(ExecutionOutcome.Completed, (await fixture.Session.WaitForExecutionFinishAsync(receipt.ExecutionId!.Value)
          .WaitAsync(timeout.Token)).Outcome);
      if (api == LlmApi.OpenAIResponses && !omitCallItemDone) {
        await ReadDraftAsync(changes, "drafted", timeout.Token);
        ToolDraftUpdate corrected = await ReadDraftAsync(changes, "drafted", timeout.Token);
        Assert.Equal(draft.EntryId, corrected.EntryId);
        Assert.Equal(background ? "{\"key\":\"abc\",\"background\":true}" : "{\"key\":\"abc\"}", corrected.Head + corrected.Tail);
      }
      if (omitCallItemDone)
        Assert.Equal("stray", (await ReadDraftAsync(changes, "discarded", timeout.Token)).CallId);
      ToolDraftUpdate promoted = await ReadDraftAsync(changes, "promoted", timeout.Token);
      Assert.Equal(draft.EntryId, promoted.EntryId);
      if (omitCallItemDone) Assert.Equal("{\"key\":\"abc\"}", promoted.Head + promoted.Tail);
      TranscriptHistoryPage history = await fixture.Session.Transcript.ReadHistoryAsync(new(TranscriptHistoryMode.Latest, 0));
      Assert.Equal(draft.EntryId, Assert.Single(history.Entries, entry => entry.Entry.Kind == TranscriptEntryKind.Tool).Entry.EntryId);

      Assert.Equal(2, providerCalls);
      Assert.Equal(1, effects);
      Assert.Equal(2, initialHandler.Requests.Count);
      Assert.All(initialHandler.Requests, request => Assert.Equal(copilot ? "Bearer fixture-copilot-token" : null, request.Authorization));
      Assert.All(first.Requests.Concat(done.Requests), request => Assert.Empty(request.SessionIds!));
      startingInstructions = WireInstructions(api, initialHandler.Requests[0]);
      Assert.NotEmpty(startingInstructions);
      Assert.Equal(startingInstructions, WireInstructions(api, initialHandler.Requests[1]));
      StoredTool tool = Assert.Single(StoredTools.Read(database));
      Assert.Equal(ExecutionOutcome.Completed, tool.Outcome);
      storedResult = Assert.IsType<string>(tool.ResultJson);
      AssertStoredOutput(storedResult, imageBytes);
      AssertNativeReplay(api, initialHandler.Requests[1], followup: false, supportsImages: true, imageBytes, background, copilot);
      initialContexts = AssertCompletedContexts(database, 2, connectionId, api);
      Assert.Contains(tool.RequestId, initialContexts.Keys);
      Assert.Equal(1, first.StreamDisposals);
      Assert.Equal(1, done.StreamDisposals);
      await AssertPublicTextAsync(fixture.Session, "hello", "done");
    }
    Assert.Equal(1, initialHandler.DisposeCalls);

    var reopenedHandler = new ControlledProviderHandler(Respond);
    await using (var reopened = new ManagedSession(database, reopenedHandler)) {
      await reopened.OpenAsync(api, new ToolCatalog([lookup]), sessionId, connectionId);
      Assert.Equal(sessionId, reopened.Session.Id);
      await AssertPublicTextAsync(reopened.Session, "hello", "done");
      await reopened.SendAsync("followup");

      Assert.Equal(3, providerCalls);
      Assert.Equal(1, effects);
      ScriptedOpenAIRequest third = Assert.Single(reopenedHandler.Requests);
      Assert.Equal(copilot ? "Bearer fixture-copilot-token" : null, third.Authorization);
      Assert.Equal(startingInstructions, WireInstructions(api, third));
      AssertNativeReplay(api, third, followup: true, supportsImages: false, imageBytes, background, copilot);
      StoredTool savedTool = Assert.Single(StoredTools.Read(database));
      Assert.Equal(storedResult, savedTool.ResultJson);
      AssertStoredOutput(savedTool.ResultJson!, imageBytes);
      AssertRestoredOutput(reopened.ReadOutput(savedTool.RequestId, savedTool.CallId), imageBytes);
      Dictionary<Guid, LlmProviderResponse> contexts = AssertCompletedContexts(database, 3, connectionId, api);
      foreach (var context in initialContexts)
        Assert.Equal(context.Value, contexts[context.Key]);
      Assert.Equal(2, StoredExecutions.Read(database).Count);
      Assert.All(StoredExecutions.Read(database), execution => Assert.Equal(ExecutionOutcome.Completed, execution.Outcome));
      Assert.Equal(2, done.StreamDisposals);
      Assert.All(done.Requests, request => Assert.Empty(request.SessionIds!));
      await AssertPublicTextAsync(reopened.Session, "hello", "done", "done");
    }
    Assert.Equal(1, reopenedHandler.DisposeCalls);
    Assert.Single(first.Requests);
    Assert.Equal(2, done.Requests.Count);

    Task<HttpResponseMessage> Respond(HttpRequestMessage request, CancellationToken token) =>
        Interlocked.Increment(ref providerCalls) switch {
          1 => firstTransport.SendAsync(request, token),
          2 or 3 => doneTransport.SendAsync(request, token),
          _ => throw new InvalidOperationException("Unexpected provider request.")
        };
  }

  [Fact]
  public async Task ProviderResponseWarningDescribesOnlyAnAcceptedResponseInTheCurrentTurn() {
    using var database = new TemporaryDatabase();
    string unfamiliar = ProviderModelStreams.ChatChunk(new { content = "hello", future_context = "private value" });
    using var accepted = new ScriptedOpenAIHandler(unfamiliar + OpenAIStreams.ChatStream());
    using var rejected = new ScriptedOpenAIHandler(unfamiliar + ProviderModelStreams.ChatChunk(new { }, "length") + "data: [DONE]\n\n");
    using var clean = new ScriptedOpenAIHandler(OpenAIStreams.ChatStream());
    using var acceptedTransport = new HttpMessageInvoker(accepted, disposeHandler: false);
    using var rejectedTransport = new HttpMessageInvoker(rejected, disposeHandler: false);
    using var cleanTransport = new HttpMessageInvoker(clean, disposeHandler: false);
    int requests = 0;
    var handler = new ControlledProviderHandler((request, token) =>
        (Interlocked.Increment(ref requests) switch {
          1 => acceptedTransport,
          2 => rejectedTransport,
          3 => cleanTransport,
          _ => throw new InvalidOperationException("Unexpected provider request.")
        }).SendAsync(request, token));
    await using var fixture = new ManagedSession(database, handler);
    await fixture.OpenAsync(LlmApi.OpenAIChatCompletions, new ToolCatalog([]));

    await fixture.SendAsync("accepted");
    SessionSnapshot snapshot = await fixture.Session.ReadSnapshotAsync();
    Assert.Equal(LlmApi.OpenAIChatCompletions, Assert.IsType<ProviderResponseWarning>(snapshot.ProviderResponseWarning).Api);
    Assert.DoesNotContain("private value", JsonSerializer.Serialize(snapshot.ProviderResponseWarning));

    await fixture.SendAsync("incomplete", ExecutionOutcome.Failed);
    Assert.Null((await fixture.Session.ReadSnapshotAsync()).ProviderResponseWarning);

    await fixture.SendAsync("clean");
    Assert.Null((await fixture.Session.ReadSnapshotAsync()).ProviderResponseWarning);
  }

  [Fact]
  public async Task ChatGptNamespacedToolLoopReplaysStableInputAndSettingsAfterReopening() {
    using var database = new TemporaryDatabase();
    using var identity = new FakeOpenAIIdentity();
    string call = ProviderModelStreams.Call.Replace("\"name\":\"lookup\"", "\"namespace\":\"urd\",\"name\":\"lookup\"");
    string reasoning = ProviderModelStreams.Reasoning.Replace("\"summary\":[]", "\"summary\":[{\"type\":\"summary_text\",\"text\":\"thought\"}]");
    using var first = new ScriptedOpenAIHandler(ProviderModelStreams.Responses([ProviderModelStreams.Message, reasoning, call]));
    using var done = new ScriptedOpenAIHandler(ProviderModelStreams.Responses(
        [ProviderModelStreams.Message.Replace("hello", "done").Replace("msg_fixture", "msg_done")], text: "done"));
    using var transport = new ChatGptLoopTransport(identity, first, done);
    using var store = TestProfileSecrets.Open(database.Path);
    using var manager = new ProviderManager(store, () => FakeOpenAIIdentity.Callback, transport, FakeOpenAIIdentity.Issuer);
    PrimarySession? session = null;
    SubagentSession? child = null;
    try {
      ProviderConnection connection = await SignInChatGptAsync(manager, identity);
      int effects = 0;
      var lookup = new TestAgentTool("lookup", (arguments, context, cancellation) => {
        Assert.Equal("abc", arguments.GetProperty("key").GetString());
        Interlocked.Increment(ref effects);
        return Task.FromResult(new ToolOutput(ToolOutputText, []));
      });
      var tools = new ToolCatalog([lookup]);
      SessionRecord record = store.Sessions.CreatePrimary(Guid.NewGuid(), Path.GetDirectoryName(database.Path)!);
      var selection = new LlmSelection(connection, "fixture-model", null, ModelFamily.Other, false);
      session = new(record, store, manager.GetModel, tools);
      await Send(session, "go", selection);
      await session.StopAcceptingUserMessagesAsync();
      await session.StopExecutionAsync().WaitAsync(TestTimeout);
      session = new(Assert.IsType<SessionRecord>(store.Sessions.Read(record.Id)), store, manager.GetModel, tools);
      await Send(session, "followup", selection);
      Assert.Equal(1, effects);
      Assert.Equal(3, transport.Requests.Count);
      JsonObject[] requests = transport.Requests.Select(request => JsonNode.Parse(request.Body)!.AsObject()).ToArray();
      Assert.All(transport.Requests, request => Assert.Equal("/v1/responses", request.Uri.AbsolutePath));
      JsonArray[] inputs = requests.Select(request => request["input"]!.AsArray()).ToArray();
      Assert.All(requests, request => {
        Assert.Null(request["instructions"]);
        Assert.Equal("fixture-model", (string?)request["model"]);
        Assert.True((bool)request["stream"]!);
        Assert.False((bool)request["store"]!);
        JsonObject ns = Assert.Single(request["tools"]!.AsArray())!.AsObject();
        Assert.Equal("namespace", (string?)ns["type"]);
        Assert.Equal("urd", (string?)ns["name"]);
        Assert.Equal("lookup", (string?)Assert.Single(ns["tools"]!.AsArray())!["name"]);
      });
      Assert.Equal("developer", (string?)inputs[0][0]!["role"]);
      Assert.Contains(inputs[0], item => (string?)item!["role"] == "developer" &&
          WireText(JsonSerializer.SerializeToElement(item["content"])) == PrimarySessionGuidance.Text);
      Assert.Equal("go", WireText(JsonSerializer.SerializeToElement(inputs[0][^1]!["content"])));
      for (int i = 1; i < inputs.Length; i++) {
        JsonObject baseline = (JsonObject)requests[0].DeepClone();
        JsonObject current = (JsonObject)requests[i].DeepClone();
        baseline.Remove("input");
        current.Remove("input");
        Assert.True(JsonNode.DeepEquals(baseline, current));
        for (int j = 0; j < inputs[i - 1].Count; j++)
          Assert.True(JsonNode.DeepEquals(inputs[i - 1][j], inputs[i][j]));
      }
      JsonNode reasoningInput = inputs[1][^3]!;
      JsonNode callInput = inputs[1][^2]!;
      JsonNode resultInput = inputs[1][^1]!;
      Assert.Equal("reasoning", (string?)reasoningInput["type"]);
      Assert.Equal("private-reasoning", (string?)reasoningInput["encrypted_content"]);
      Assert.Equal("thought", (string?)reasoningInput["summary"]![0]!["text"]);
      Assert.Equal("function_call", (string?)callInput["type"]);
      Assert.Equal("urd", (string?)callInput["namespace"]);
      Assert.Equal("call_fixture", (string?)callInput["call_id"]);
      Assert.Equal("abc", (string?)JsonNode.Parse((string)callInput["arguments"]!)!["key"]);
      Assert.Equal("function_call_output", (string?)resultInput["type"]);
      Assert.Equal("call_fixture", (string?)resultInput["call_id"]);
      Assert.Contains(ToolOutputText, resultInput["output"]!.ToJsonString(), StringComparison.Ordinal);
      Assert.Equal("followup", WireText(JsonSerializer.SerializeToElement(inputs[2][^1]!["content"])));
      Assert.All(first.Requests.Concat(done.Requests), request => AssertSessionHeader(request, record.Id));

      await session.StopAcceptingUserMessagesAsync();
      await session.StopExecutionAsync().WaitAsync(TestTimeout);
      SessionRecord otherRecord = store.Sessions.CreatePrimary(Guid.NewGuid(), Path.GetDirectoryName(database.Path)!);
      Assert.NotEqual(record.Id, otherRecord.Id);
      session = new(otherRecord, store, manager.GetModel, tools);
      await Send(session, "other", selection);
      Assert.Equal(4, transport.Requests.Count);
      AssertSessionHeader(done.Requests[^1], otherRecord.Id);

      await session.StopAcceptingUserMessagesAsync();
      await session.StopExecutionAsync().WaitAsync(TestTimeout);
      session = null;
      SessionRecord childRecord = store.Sessions.CreateSubagent(Guid.NewGuid(), record.Id, "owning-call");
      Assert.NotEqual(record.Id, childRecord.Id);
      child = new(Assert.IsType<SessionRecord>(store.Sessions.Read(childRecord.Id)), store, manager.GetModel,
          ModelBucket.Small, tools);
      Guid childExecution = await child.StartAssignmentAsync("child task", null, selection).WaitAsync(TestTimeout);
      Assert.Equal(ExecutionOutcome.Completed,
          (await child.WaitForExecutionFinishAsync(childExecution).WaitAsync(TestTimeout)).Outcome);
      Assert.Equal(5, transport.Requests.Count);
      AssertSessionHeader(done.Requests[^1], childRecord.Id);
      Assert.DoesNotContain(record.Id.ToString(), done.Requests[^1].SessionIds!);
    } finally {
      try {
        if (child is not null) {
          await child.StopAcceptingUserMessagesAsync();
          await child.StopExecutionAsync().WaitAsync(TestTimeout);
        }
        if (session is not null) {
          await session.StopAcceptingUserMessagesAsync();
          await session.StopExecutionAsync().WaitAsync(TestTimeout);
        }
      } finally {
        await manager.ShutdownAsync().WaitAsync(TestTimeout);
      }
    }

    async Task Send(PrimarySession target, string text, LlmSelection selection) {
      UserMessageReceipt receipt = await target.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, text, selection));
      Assert.Equal(MessageAcceptance.Accepted, receipt.Acceptance);
      Assert.Equal(ExecutionOutcome.Completed,
          (await target.WaitForExecutionFinishAsync(Assert.IsType<Guid>(receipt.ExecutionId)).WaitAsync(TestTimeout)).Outcome);
    }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task ChatGptWaitsForBufferedOutputAndRetriesOnlyAfterTheDeadline(bool stall) {
    using var database = new TemporaryDatabase();
    using var identity = new FakeOpenAIIdentity();
    using var store = TestProfileSecrets.Open(database.Path);
    string stream = ProviderModelStreams.Responses();
    using var fallback = new ScriptedOpenAIHandler(stream);
    using var transport = new ChatGptLoopTransport(identity, fallback, fallback);
    var clock = new ManualProviderClock();
    var waiting = Signal();
    var release = Signal();
    using var slow = new LoopSocket([stream]) {
      AfterCreated = async cancellation => {
        waiting.TrySetResult();
        await release.Task.WaitAsync(cancellation);
      }
    };
    List<ProviderDiagnostic> diagnostics = [];
    using var manager = new ProviderManager(store, () => FakeOpenAIIdentity.Callback, transport, FakeOpenAIIdentity.Issuer,
        connectSocket: (_, _, _) => Task.FromResult<WebSocket>(slow),
        diagnose: diagnostics.Add, readClock: clock);
    ProviderConnection connection = await SignInChatGptAsync(manager, identity);
    var session = new PrimarySession(store.Sessions.CreatePrimary(Guid.NewGuid(), Path.GetDirectoryName(database.Path)!),
        store, manager.GetModel, new ToolCatalog([]));
    try {
      var selection = new LlmSelection(connection, "fixture-model", null, ModelFamily.Other, false);
      UserMessageReceipt receipt = await session.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, "go", selection));
      Guid execution = Assert.IsType<Guid>(receipt.ExecutionId);
      await waiting.Task.WaitAsync(TestTimeout);
      Assert.Equal(TimeSpan.FromMinutes(2), await clock.NextDelayAsync());
      Assert.Equal(TimeSpan.FromMinutes(10), await clock.NextDelayAsync());
      clock.Advance(TimeSpan.FromMinutes(2));
      Assert.False(slow.Disposed);
      var warning = Assert.Single(diagnostics);
      Assert.Equal("stream-slow", warning.Stage);
      Assert.Equal("websocket", warning.Transport);
      Assert.Equal(120_000, warning.StreamActivity?.ModelIdleMs);
      Assert.Single(manager.ReadHealth(connection.Id).SlowStreams);
      Assert.Empty(transport.Requests);
      if (stall)
        clock.Advance(TimeSpan.FromMinutes(8));
      else
        release.SetResult();
      await AssertExecutionOutcomeAsync(session, execution, ExecutionOutcome.Completed);
      Assert.Single(slow.Requests);
      Assert.Equal(stall ? 1 : 0, transport.Requests.Count);
      if (stall) {
        Assert.Equal("No model progress for 10 minutes", diagnostics[1].RetryReason());
        Assert.Equal(ProviderRecovery.HttpsRetrySucceeded, diagnostics[^1].Recovery);
      } else {
        Assert.Equal("stream-progress-resumed", diagnostics[^1].Stage);
      }
      Assert.Equal(ProviderHealthState.Healthy, manager.ReadHealth(connection.Id).State);
      Assert.Empty(manager.ReadHealth(connection.Id).SlowStreams);
      Assert.Empty(manager.ReadHealth(connection.Id).Retries);
      Assert.Equal(0, clock.PendingTimers);
    } finally {
      release.TrySetResult();
      await session.StopAcceptingUserMessagesAsync();
      await session.StopExecutionAsync().WaitAsync(TestTimeout);
      await manager.ShutdownAsync().WaitAsync(TestTimeout);
    }
  }

  [Theory]
  [InlineData("retraction")]
  [InlineData("retry")]
  [InlineData("pause")]
  public async Task SilentRetryAfterProviderRetractionStillWakesForSavedWork(string readyAt) {
    using var database = new TemporaryDatabase();
    using var identity = new FakeOpenAIIdentity();
    using var store = TestProfileSecrets.Open(database.Path);
    string partial = ProviderModelStreams.Responses(terminal: null, text: "discard", itemDone: false);
    using var first = new ScriptedOpenAIHandler(partial) { HoldAtEnd = true };
    using var retry = readyAt == "pause"
        ? new ScriptedOpenAIHandler("""{"error":{"code":"insufficient_quota"}}""", "application/json", System.Net.HttpStatusCode.TooManyRequests)
        : new ScriptedOpenAIHandler("") { HoldAtEnd = true };
    using var transport = new ChatGptLoopTransport(identity, first, retry);
    var clock = new ManualProviderClock();
    using var manager = new ProviderManager(store, () => FakeOpenAIIdentity.Callback, transport, FakeOpenAIIdentity.Issuer,
        readClock: clock);
    ProviderConnection connection = await SignInChatGptAsync(manager, identity);
    using var stop = new CancellationTokenSource();
    var ready = Signal();
    var paused = Signal();
    var resume = Signal();
    int retractions = 0;
    var activity = new SessionActivityPhase("Preparing");
    var selection = new LlmSelection(connection, "fixture-model", null, ModelFamily.Other, false);
    var options = selection.CreateChatOptions();
    (options.AdditionalProperties ??= new())[UsageContext.PropertyName] = new UsageContext(null, null, "conversation") {
      ObserveProviderWait = activity.SetProviderWait,
      WaitForResume = (_, _, token) => {
        paused.SetResult();
        return resume.Task.WaitAsync(token);
      }
    };
    var read = LlmResponseRunner.RunAsync(manager.GetModel(selection), [new(ChatRole.User, "go")],
        options, Guid.NewGuid(), _ => Task.CompletedTask, (_, _) => Task.CompletedTask,
        RetractAsync, stop.Token, activity: activity, backgroundReady: ready.Task);
    try {
      await first.ReachedEnd.Task.WaitAsync(TestTimeout);
      clock.Advance(TimeSpan.FromSeconds(45));
      if (readyAt != "retraction") {
        if (readyAt == "pause") {
          await paused.Task.WaitAsync(TestTimeout);
          Assert.False(activity.WaitingForResponse);
        } else {
          await retry.ReachedEnd.Task.WaitAsync(TestTimeout);
        }
        ready.SetResult();
        resume.SetResult();
      }
      var response = await read.WaitAsync(TestTimeout);
      Assert.IsType<LlmResponseRunner.BackgroundResultReadyException>(response.Failure);
      Assert.False(response.OutputObserved);
      Assert.Equal(readyAt == "pause" ? 2 : 1, retractions);
      Assert.Equal(readyAt == "retraction" ? 1 : 2, transport.Requests.Count);
      Assert.Equal(1, first.StreamDisposals);
      Assert.Equal(readyAt == "retraction" ? 0 : 1, retry.StreamDisposals);
    } finally {
      await stop.CancelAsync();
      await read.WaitAsync(TestTimeout);
      await manager.ShutdownAsync().WaitAsync(TestTimeout);
    }

    Task RetractAsync() {
      retractions++;
      if (readyAt == "retraction")
        ready.SetResult();
      return Task.CompletedTask;
    }
  }

  [Fact]
  public async Task ChatGptErrorFollowedByFailedResponseRetractsAndRetriesTheSameRequest() {
    using var database = new TemporaryDatabase();
    using var identity = new FakeOpenAIIdentity();
    using var store = TestProfileSecrets.Open(database.Path);
    string stream = ProviderModelStreams.Responses(terminal: null, text: "discard", itemDone: false) +
        OpenAIStreams.Event("error", new {
          type = "error", sequence_number = 2, error = new { code = "server_error", message = "private details" }
        }) + OpenAIStreams.FailedResponse(3) + "data: [DONE]\n\n";
    using var first = new ScriptedOpenAIHandler(stream);
    using var second = new ScriptedOpenAIHandler(ProviderModelStreams.Responses());
    using var transport = new ChatGptLoopTransport(identity, first, second);
    List<ProviderDiagnostic> diagnostics = [];
    using var manager = new ProviderManager(store, () => FakeOpenAIIdentity.Callback, transport, FakeOpenAIIdentity.Issuer,
        diagnose: diagnostics.Add, retryClock: new ImmediateRetryClock());
    ProviderConnection connection = await SignInChatGptAsync(manager, identity);
    var session = new PrimarySession(store.Sessions.CreatePrimary(Guid.NewGuid(), Path.GetDirectoryName(database.Path)!),
        store, manager.GetModel, new ToolCatalog([]));
    try {
      var selection = new LlmSelection(connection, "fixture-model", null, ModelFamily.Other, false);
      UserMessageReceipt receipt = await session.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, "go", selection));
      await AssertExecutionOutcomeAsync(session, Assert.IsType<Guid>(receipt.ExecutionId), ExecutionOutcome.Completed);
      await AssertPublicTextAsync(session, "hello");
      Assert.Equal(2, transport.Requests.Count);
      Assert.Equal(transport.Requests[0].Body, transport.Requests[1].Body);
      Assert.Equal(1, first.StreamDisposals);
      var diagnostic = Assert.Single(diagnostics);
      Assert.Equal(ProviderFailure.ProviderUnavailable, diagnostic.Failure);
      Assert.Equal(ProviderStreamTerminalKind.StandaloneError, diagnostic.SdkTerminal);
      Assert.Equal(new ProviderStreamFailure(ProviderStreamTerminalErrorCode.ServerError, ProviderFailureKind.Transient,
          "StreamingResponseFailedUpdate"), diagnostic.StreamFailure);
      Assert.DoesNotContain("private details", JsonSerializer.Serialize(diagnostic), StringComparison.Ordinal);
      var usage = store.Usage.Read(session.Id, null, null).Recent;
      Assert.Equal(2, usage.Count);
      var failed = Assert.Single(usage, attempt => attempt.Id == diagnostic.StreamActivity?.UsageId);
      Assert.Equal(13, failed.Tokens?.TotalTokens);
    } finally {
      await session.StopAcceptingUserMessagesAsync();
      await session.StopExecutionAsync().WaitAsync(TestTimeout);
      await manager.ShutdownAsync().WaitAsync(TestTimeout);
    }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task SilentChatGptHttpsStreamRetriesOnceThenEndsTheTurn(bool silentAgain) {
    using var database = new TemporaryDatabase();
    using var identity = new FakeOpenAIIdentity();
    using var store = TestProfileSecrets.Open(database.Path);
    string partial = ProviderModelStreams.Responses(terminal: null, text: "discard", itemDone: false);
    using var first = new ScriptedOpenAIHandler(partial) { HoldAtEnd = true };
    using var second = new ScriptedOpenAIHandler(silentAgain ? partial : ProviderModelStreams.Responses()) { HoldAtEnd = silentAgain };
    using var transport = new ChatGptLoopTransport(identity, first, second);
    var clock = new ManualProviderClock();
    List<ProviderDiagnostic> diagnostics = [];
    using var manager = new ProviderManager(store, () => FakeOpenAIIdentity.Callback, transport, FakeOpenAIIdentity.Issuer,
        diagnose: diagnostics.Add, readClock: clock);
    ProviderConnection connection = await SignInChatGptAsync(manager, identity);
    var session = new PrimarySession(store.Sessions.CreatePrimary(Guid.NewGuid(), Path.GetDirectoryName(database.Path)!),
        store, manager.GetModel, new ToolCatalog([]));
    try {
      var selection = new LlmSelection(connection, "fixture-model", null, ModelFamily.Other, false);
      UserMessageReceipt receipt = await session.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, "go", selection));
      Guid execution = Assert.IsType<Guid>(receipt.ExecutionId);
      await first.ReachedEnd.Task.WaitAsync(TestTimeout);
      clock.Advance(TimeSpan.FromSeconds(45));
      if (silentAgain) {
        await second.ReachedEnd.Task.WaitAsync(TestTimeout);
        Assert.Equal(new ProviderHealthRetry(session.Id, "No response data for 45 seconds"),
            Assert.Single(manager.ReadHealth(connection.Id).Retries));
        clock.Advance(TimeSpan.FromSeconds(45));
        await AssertExecutionOutcomeAsync(session, execution, ExecutionOutcome.Failed);
        Assert.Null((await session.ReadSnapshotAsync()).Pauses);
        Assert.Empty(StoredLlmResponses.Read(database));
      } else {
        await AssertExecutionOutcomeAsync(session, execution, ExecutionOutcome.Completed);
        await AssertPublicTextAsync(session, "hello");
      }
      Assert.Equal(2, transport.Requests.Count);
      Assert.Equal(transport.Requests[0].Body, transport.Requests[1].Body);
      Assert.Equal(1, first.StreamDisposals);
      Assert.Equal(1, second.StreamDisposals);
      Assert.Empty(manager.ReadHealth(connection.Id).Retries);
      Assert.Equal(silentAgain ? 3 : 2, diagnostics.Count);
      Assert.Equal(ProviderRecovery.RetryingOnHttps, diagnostics[0].Recovery);
      Assert.Equal(silentAgain ? ProviderRecovery.HttpsRetryFailed : ProviderRecovery.HttpsRetrySucceeded, diagnostics[^1].Recovery);
      Assert.Equal(diagnostics[0].RecoveryId, diagnostics[^1].RecoveryId);
      var usage = store.Usage.Read(session.Id, null, null).Recent;
      Assert.All(diagnostics, item => {
        Assert.Equal("stream-transport-timeout", item.Stage);
        Assert.Equal(200, item.HttpStatus);
        var activity = Assert.IsType<ProviderStreamActivity>(item.StreamActivity);
        Assert.Equal(45_000, activity.LastByteAgoMs);
        Assert.Equal(45_000, activity.ModelIdleMs);
        Assert.NotNull(activity.LastModelUpdate);
        Assert.Contains(usage, request => request.Id == activity.UsageId);
      });
      if (silentAgain)
        Assert.NotEqual(diagnostics[0].StreamActivity!.UsageId, diagnostics[1].StreamActivity!.UsageId);
      Assert.Equal(ProviderHealthState.Healthy, manager.ReadHealth(connection.Id).State);
    } finally {
      await session.StopAcceptingUserMessagesAsync();
      await session.StopExecutionAsync().WaitAsync(TestTimeout);
      await manager.ShutdownAsync().WaitAsync(TestTimeout);
    }
  }

  private const string SocketLimitRejection = """
      data: {"type":"error","status":400,"error":{"type":"invalid_request_error","code":"websocket_connection_limit_reached"}}
      """;

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task SocketRecoveryCannotSwitchCredentialsBetweenAttempts(bool lostReply) {
    using var database = new TemporaryDatabase();
    using var identity = new FakeOpenAIIdentity();
    using var store = TestProfileSecrets.Open(database.Path);
    using var https = new ScriptedOpenAIHandler(ProviderModelStreams.Responses());
    using var transport = new ChatGptLoopTransport(identity, https);
    using var first = new LoopSocket(lostReply ? [] : [SocketLimitRejection]);
    using var second = new LoopSocket([ProviderModelStreams.Responses()]);
    Guid connectionId = Guid.Empty;
    int handshakes = 0;
    Task<WebSocket> Connect(string token, Guid? session, CancellationToken cancellation) {
      if (++handshakes > 1) return Task.FromResult<WebSocket>(second);
      // Simulate another request finishing a token refresh while this socket is in flight.
      ProviderState state = store.Providers.Get(connectionId);
      Assert.True(store.Providers.SaveRefresh(connectionId, state.Generation, state.CredentialVersion,
          state.Credentials! with { AccessToken = "synthetic-renewed" }));
      return Task.FromResult<WebSocket>(first);
    }
    using var manager = new ProviderManager(store, () => FakeOpenAIIdentity.Callback, transport, FakeOpenAIIdentity.Issuer,
        connectSocket: Connect);
    try {
      ProviderConnection connection = await SignInChatGptAsync(manager, identity);
      connectionId = connection.Id;
      using var client = manager.CreateChatClient(connection);
      using var run = new ResponsesSocketRun();
      var options = new ChatOptions { ModelId = "fixture-model", AdditionalProperties = new() {
        [ModelConversation.SessionIdProperty] = Guid.NewGuid(), [ResponsesSocketRun.PropertyName] = run
      } };
      var failure = await Assert.ThrowsAsync<ProviderOperationException>(() =>
          client.GetResponseAsync([new(ChatRole.User, "go")], options).WaitAsync(TestTimeout));
      Assert.Equal(ProviderFailure.ConnectionChanged, failure.Failure);
      Assert.Single(first.Requests);
      Assert.Equal(1, handshakes);
      Assert.Empty(transport.Requests);
    } finally {
      await manager.ShutdownAsync().WaitAsync(TestTimeout);
    }
  }

  [Theory]
  [InlineData("invalid-frame")]
  [InlineData("policy-close")]
  [InlineData("partial-output")]
  [InlineData("https-first")]
  public async Task ResponsesRetryRequiresTransientFailureAndRetractableOutput(string scenario) {
    using var database = new TemporaryDatabase();
    using var store = TestProfileSecrets.Open(database.Path);
    using var socket = new LoopSocket(scenario switch {
      "invalid-frame" => ["""data: {"type":"error","stream_id":"other","code":"server_error"}"""],
      "partial-output" => [ProviderModelStreams.Responses(terminal: null, text: "partial", itemDone: false)],
      _ => []
    }, closeWhenExhausted: scenario == "policy-close") { PeerClose = WebSocketCloseStatus.PolicyViolation };
    using var first = new ScriptedOpenAIHandler("", "application/json", System.Net.HttpStatusCode.BadGateway);
    using var done = new ScriptedOpenAIHandler(ProviderModelStreams.Responses());
    using var identity = new FakeOpenAIIdentity();
    using var transport = new ChatGptLoopTransport(identity, first, done);
    using var manager = new ProviderManager(store, () => FakeOpenAIIdentity.Callback, transport,
        connectSocket: (_, _, _) => scenario == "https-first" ? Task.FromException<WebSocket>(new WebSocketException())
            : Task.FromResult<WebSocket>(socket));
    try {
      ProviderConnection connection = await manager.AddOpenAIAsync("Synthetic API");
      await manager.SetApiKeyAsync(connection, "synthetic-key");
      using var client = manager.CreateChatClient(connection);
      using var run = new ResponsesSocketRun();
      var options = new ChatOptions { ModelId = "fixture-model", AdditionalProperties = new() {
        [ModelConversation.SessionIdProperty] = Guid.NewGuid(), [ResponsesSocketRun.PropertyName] = run
      } };
      if (scenario == "https-first") {
        await ReadAsync();
        Assert.Equal(Assert.Single(first.Requests).Body, Assert.Single(done.Requests).Body);
        return;
      }
      await Assert.ThrowsAsync<ProviderOperationException>(ReadAsync);
      Assert.Single(socket.Requests);
      Assert.Empty(transport.Requests);

      async Task ReadAsync() {
        await foreach (var _ in client.GetStreamingResponseAsync([new(ChatRole.User, "go")], options)) { /* No retraction support. */ }
      }
    } finally {
      await manager.ShutdownAsync().WaitAsync(TestTimeout);
    }
  }

  [Theory]
  [InlineData("server-error")]
  [InlineData("lost-reply")]
  [InlineData("silent-stream")]
  [InlineData("rate-limit")]
  public async Task HttpsRetryStopsOnLostReplyButHonorsExplicitRateLimits(string failure) {
    using var database = new TemporaryDatabase();
    using var identity = new FakeOpenAIIdentity();
    using var store = TestProfileSecrets.Open(database.Path);
    using var socket = new LoopSocket([], closeWhenExhausted: true);
    var clock = new ManualProviderClock();
    using var fallback = failure switch {
      "rate-limit" => new ScriptedOpenAIHandler("{}", "application/json", System.Net.HttpStatusCode.TooManyRequests),
      "server-error" => new ScriptedOpenAIHandler("{}", "application/json", System.Net.HttpStatusCode.BadGateway),
      "lost-reply" => new ScriptedOpenAIHandler("") { FailAtEnd = true },
      _ => new ScriptedOpenAIHandler(ProviderModelStreams.Responses(terminal: null, text: "discard", itemDone: false)) {
        HoldAtEnd = true
      }
    };
    using var done = new ScriptedOpenAIHandler(ProviderModelStreams.Responses());
    using var transport = new ChatGptLoopTransport(identity, fallback, done);
    using var manager = new ProviderManager(store, () => FakeOpenAIIdentity.Callback, transport, FakeOpenAIIdentity.Issuer,
        connectSocket: (_, _, _) => Task.FromResult<WebSocket>(socket), readClock: clock, retryClock: new ImmediateRetryClock());
    ProviderConnection connection = await SignInChatGptAsync(manager, identity);
    var session = new PrimarySession(store.Sessions.CreatePrimary(Guid.NewGuid(), Path.GetDirectoryName(database.Path)!),
        store, manager.GetModel, new ToolCatalog([]));
    try {
      var paused = Signal();
      using var subscription = await session.SubscribeAsync(change => {
        if (change.Status == "paused") paused.TrySetResult();
      }, watched: true);
      var selection = new LlmSelection(connection, "fixture-model", null, ModelFamily.Other, false);
      var receipt = await session.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, "go", selection));
      Guid execution = Assert.IsType<Guid>(receipt.ExecutionId);
      var run = session.WaitForExecutionFinishAsync(execution);
      if (failure == "silent-stream") {
        await fallback.ReachedEnd.Task.WaitAsync(TestTimeout);
        Assert.Equal(new ProviderHealthRetry(session.Id, "WebSocket closed: service restart (1012)"),
            Assert.Single(manager.ReadHealth(connection.Id).Retries));
        clock.Advance(TimeSpan.FromSeconds(45));
      }
      await Task.WhenAny(paused.Task, run).WaitAsync(TestTimeout);
      Assert.False(paused.Task.IsCompleted);
      SessionExecutionResult result = await run.WaitAsync(TestTimeout);
      Assert.Single(socket.Requests);
      Assert.Empty(manager.ReadHealth(connection.Id).Retries);
      if (failure == "rate-limit") {
        Assert.Equal(ExecutionOutcome.Completed, result.Outcome);
        Assert.Equal(Assert.Single(fallback.Requests).Body, Assert.Single(done.Requests).Body);
        await AssertPublicTextAsync(session, "hello");
      } else {
        Assert.Single(transport.Requests);
        Assert.Equal(ExecutionOutcome.Failed, result.Outcome);
        SessionSnapshot snapshot = await session.ReadSnapshotAsync();
        Assert.True(snapshot.CanContinue);
        Assert.Null(snapshot.Pauses);
        Assert.Contains("service restart (1012). HTTPS retry failed", snapshot.LastSettlement?.Error, StringComparison.Ordinal);
        Assert.Contains(failure switch {
          "server-error" => "HTTP 502",
          "lost-reply" => "IOException",
          _ => "Timed out waiting for data"
        }, snapshot.LastSettlement?.Error, StringComparison.Ordinal);
        Assert.Empty(StoredLlmResponses.Read(database));
        Assert.Equal(2, store.Usage.Read(session.Id, null, null).Recent.Count);
        Assert.Equal(ProviderHealthState.Healthy, manager.ReadHealth(connection.Id).State);
      }
    } finally {
      await session.StopAcceptingUserMessagesAsync();
      await session.StopExecutionAsync().WaitAsync(TestTimeout);
      await manager.ShutdownAsync().WaitAsync(TestTimeout);
    }
  }

  public enum SocketScenario { Healthy, ApiKey, PartialStream, NoReply, FailedSend, ServerError, Restart, Recovered, HttpsFailed, HttpsCancelled }

  [Theory]
  [InlineData(SocketScenario.Healthy)]
  [InlineData(SocketScenario.ApiKey)]
  [InlineData(SocketScenario.PartialStream)]
  [InlineData(SocketScenario.NoReply)]
  [InlineData(SocketScenario.FailedSend)]
  [InlineData(SocketScenario.ServerError)]
  [InlineData(SocketScenario.Restart)]
  [InlineData(SocketScenario.Recovered)]
  [InlineData(SocketScenario.HttpsFailed)]
  [InlineData(SocketScenario.HttpsCancelled)]
  public async Task ResponsesToolLoopUsesSocketContinuation(SocketScenario scenario) {
    bool apiKey = scenario == SocketScenario.ApiKey;
    bool partialStream = scenario == SocketScenario.PartialStream;
    bool uncertain = partialStream || scenario is SocketScenario.NoReply or SocketScenario.FailedSend or SocketScenario.ServerError;
    bool retryContinuation = scenario is SocketScenario.Restart or SocketScenario.Recovered or SocketScenario.HttpsFailed or SocketScenario.HttpsCancelled;
    bool httpsCancelled = scenario == SocketScenario.HttpsCancelled;
    using var database = new TemporaryDatabase();
    using var identity = new FakeOpenAIIdentity();
    string call = apiKey ? ProviderModelStreams.Call : ProviderModelStreams.Call.Replace("\"name\":\"lookup\"", "\"namespace\":\"urd\",\"name\":\"lookup\"");
    string reasoning = ProviderModelStreams.Reasoning.Replace("\"summary\":[]", "\"summary\":[{\"type\":\"summary_text\",\"text\":\"thought\"}]");
    string firstStream = ReorderCompletedOutput(ProviderModelStreams.Responses([ProviderModelStreams.Message, reasoning, call],
        terminal: partialStream ? null : "response.completed"));
    string doneStream = ProviderModelStreams.Responses(
        [ProviderModelStreams.Message.Replace("hello", "done").Replace("msg_fixture", "msg_done")], text: "done")
        .Replace("resp_fixture", "resp_done");
    string followupStream = doneStream.Replace("resp_done", "resp_followup").Replace("msg_done", "msg_followup");
    string httpsStream = httpsCancelled ? "" : doneStream;
    using var https = scenario == SocketScenario.HttpsFailed
        ? new ScriptedOpenAIHandler("""{"error":{"code":"invalid_request","message":"invalid fixture request"}}""",
            "application/json", System.Net.HttpStatusCode.BadRequest)
        : new ScriptedOpenAIHandler(httpsStream) { HoldAtEnd = httpsCancelled };
    using var transport = new ChatGptLoopTransport(identity, https, https);
    using var store = TestProfileSecrets.Open(database.Path);
    var sockets = new List<LoopSocket>();
    List<ProviderDiagnostic> diagnostics = [];
    var handshakes = new List<(string Token, Guid? Session)>();
    Task<WebSocket> Connect(string token, Guid? sessionId, CancellationToken cancellation) {
      cancellation.ThrowIfCancellationRequested();
      handshakes.Add((token, sessionId));
      string[] streams = [followupStream];
      if (sockets.Count == 0) {
        const string rejection = """
            data: {"type":"error","status":400,"error":{"type":"invalid_request_error","code":"previous_response_not_found","param":"previous_response_id","message":"Expired."}}
            """;
        streams = scenario switch {
          SocketScenario.PartialStream => [firstStream],
          SocketScenario.NoReply or SocketScenario.FailedSend => [],
          SocketScenario.ServerError => ["""data: {"type":"error","code":"server_error","message":"Private detail"}"""],
          SocketScenario.Restart => [firstStream],
          _ => [firstStream, retryContinuation ? rejection : doneStream]
        };
      }
      var socket = new LoopSocket(streams, closeWhenExhausted: scenario == SocketScenario.Restart) {
        FailSend = sockets.Count == 0 && scenario == SocketScenario.FailedSend
      };
      sockets.Add(socket);
      return Task.FromResult<WebSocket>(socket);
    }
    using var manager = new ProviderManager(store, () => FakeOpenAIIdentity.Callback, transport, FakeOpenAIIdentity.Issuer,
        connectSocket: Connect, diagnose: diagnostics.Add);
    PrimarySession? session = null;
    LlmSelection selection = null!;
    try {
      ProviderConnection connection = apiKey ? await manager.AddOpenAIAsync("Synthetic API") : await SignInChatGptAsync(manager, identity);
      if (apiKey) await manager.SetApiKeyAsync(connection, "synthetic-key");
      int effects = 0;
      var tools = new ToolCatalog([new TestAgentTool("lookup", (arguments, _, _) => {
        Assert.Equal("abc", arguments.GetProperty("key").GetString());
        Interlocked.Increment(ref effects);
        return Task.FromResult(new ToolOutput(ToolOutputText, []));
      })]);
      SessionRecord record = store.Sessions.CreatePrimary(Guid.NewGuid(), Path.GetDirectoryName(database.Path)!);
      selection = new LlmSelection(connection, "fixture-model", null, ModelFamily.Other, false);
      session = new(record, store, manager.GetModel, tools);
      var paused = Signal();
      using var subscription = await session.SubscribeAsync(change => {
        if (change.Status == "paused") paused.TrySetResult();
      }, watched: true);
      UserMessageReceipt first = await session.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, "go", selection));
      Guid executionId = Assert.IsType<Guid>(first.ExecutionId);
      Task<SessionExecutionResult> run = session.WaitForExecutionFinishAsync(executionId).WaitAsync(TestTimeout);
      if (!httpsCancelled) {
        await Task.WhenAny(paused.Task, run);
        Assert.False(paused.Task.IsCompleted);
      }
      if (httpsCancelled) {
        await https.ReachedEnd.Task.WaitAsync(TestTimeout);
        await session.StopExecutionAsync().WaitAsync(TestTimeout);
      }
      SessionExecutionResult result = await run;
      Assert.Single(sockets);
      (string, Guid?) expectedHandshake = apiKey ? ("synthetic-key", null) : ("synthetic-access-1", record.Id);
      Assert.Equal(expectedHandshake, Assert.Single(handshakes));
      if (retryContinuation) {
        var (execution, recoveryOutcome) = scenario switch {
          SocketScenario.HttpsFailed => (ExecutionOutcome.Failed, ProviderRecovery.HttpsRetryFailed),
          SocketScenario.HttpsCancelled => (ExecutionOutcome.Cancelled, ProviderRecovery.HttpsRetryCancelled),
          _ => (ExecutionOutcome.Completed, ProviderRecovery.HttpsRetrySucceeded)
        };
        Assert.Equal(execution, result.Outcome);
        ProviderDiagnostic[] recovery = diagnostics.Where(entry => entry.Recovery is not null).ToArray();
        Assert.Equal([ProviderRecovery.RetryingOnHttps, recoveryOutcome], recovery.Select(entry => entry.Recovery));
        Assert.NotNull(recovery[0].RecoveryId);
        Assert.Equal(recovery[0].RecoveryId, recovery[1].RecoveryId);
        Assert.True(recovery[0].WebSocketReused);
        Assert.True(recovery[0].WebSocketContinuation);
        if (scenario == SocketScenario.Restart) {
          Assert.Equal(1012, recovery[0].WebSocketCloseStatus);
          Assert.Equal("PeerClosed", recovery[0].WebSocketReceiveFailure);
        } else {
          Assert.Equal(400, recovery[0].WireTerminal?.EventStatusCode);
          Assert.Equal("Previous response not found", recovery[0].RetryReason());
        }
        Assert.Equal(3, store.Usage.Read(session.Id, null, null).Recent.Count);
        Assert.Equal(1, effects);
        Assert.Equal(2, sockets[0].Requests.Count);
        Assert.True(sockets[0].Disposed);
        ScriptedOpenAIRequest retry = Assert.Single(transport.Requests);
        Assert.Equal("https", retry.Uri.Scheme);
        using var body = JsonDocument.Parse(retry.Body);
        Assert.Equal(["go"], UserInputs(body.RootElement));
        Assert.False(body.RootElement.TryGetProperty("previous_response_id", out _));
        Assert.True(body.RootElement.GetProperty("stream").GetBoolean());
        Assert.False(body.RootElement.GetProperty("store").GetBoolean());
        Assert.Contains(body.RootElement.GetProperty("input").EnumerateArray(),
            item => item.TryGetProperty("type", out JsonElement type) && type.GetString() == "function_call_output"
                && item.GetProperty("call_id").GetString() == "call_fixture");
        Assert.Equal(ExecutionOutcome.Completed, (await Send(session, "after HTTPS")).Outcome);
        Assert.Equal(2, sockets.Count);
        Assert.Single(transport.Requests);
        return;
      }
      if (uncertain) {
        Assert.Equal(ExecutionOutcome.Completed, result.Outcome);
        Assert.Equal(2, store.Usage.Read(session.Id, null, null).Recent.Count);
        Assert.Equal(0, effects);
        Assert.Empty(StoredTools.Read(database));
        LlmProviderResponse accepted = Assert.Single(ReadProviderResponses(database)).Value;
        Assert.Equal("done", LlmProviderContext.Restore(accepted).Text);
        Assert.Equal("done", StoredLlmResponses.ReadText(database));
        Assert.Single(sockets[0].Requests);
        Assert.True(sockets[0].Disposed);

        ScriptedOpenAIRequest fallback = Assert.Single(transport.Requests);
        Assert.Equal("https", fallback.Uri.Scheme);
        using var fallbackBody = JsonDocument.Parse(fallback.Body);
        Assert.Equal(["go"], UserInputs(fallbackBody.RootElement));
        Assert.False(fallbackBody.RootElement.TryGetProperty("previous_response_id", out _));
        Assert.DoesNotContain("function_call_output", fallback.Body, StringComparison.Ordinal);
        Assert.Equal([ProviderRecovery.RetryingOnHttps, ProviderRecovery.HttpsRetrySucceeded], diagnostics.Select(item => item.Recovery));
        var diagnostic = diagnostics[0];
        Assert.NotNull(diagnostic.RecoveryId);
        Assert.Equal(diagnostic.RecoveryId, diagnostics[1].RecoveryId);
        Assert.False(diagnostic.WebSocketContinuation);
        Assert.True(diagnostic.WebSocketFrameBytes > 0);
        var activity = Assert.IsType<ProviderStreamActivity>(diagnostic.StreamActivity);
        Assert.Equal(partialStream || scenario == SocketScenario.ServerError, activity.BodyBytes > 0);
        Assert.Equal(partialStream, activity.OutputEvents > 0);
        Assert.Contains(store.Usage.Read(session.Id, null, null).Recent, attempt => attempt.Id == activity.UsageId);
        Assert.Equal(scenario switch {
          SocketScenario.ServerError => "Server error",
          SocketScenario.FailedSend => "WebSocket connection lost",
          _ => "WebSocket read failed"
        }, diagnostic.RetryReason());
        Assert.DoesNotContain("Private detail", JsonSerializer.Serialize(diagnostics), StringComparison.Ordinal);
        Assert.Equal(ProviderHealthState.Healthy, manager.ReadHealth(connection.Id).State);

        Assert.Equal(ExecutionOutcome.Completed, (await Send(session, "after HTTPS")).Outcome);
        Assert.Equal(2, sockets.Count);
        Assert.Equal(expectedHandshake, handshakes[1]);
        JsonObject nextRun = Assert.Single(sockets[1].Requests);
        Assert.Null(nextRun["previous_response_id"]);
        Assert.Equal(["go", "after HTTPS"], UserInputs(JsonSerializer.SerializeToElement(nextRun)));
        Assert.Single(transport.Requests);
        return;
      }
      Assert.Empty(transport.Requests);
      Assert.Equal(ExecutionOutcome.Completed, result.Outcome);
      Assert.Equal(1, effects);
      Assert.Equal(2, sockets[0].Requests.Count);
      JsonObject initial = sockets[0].Requests[0];
      JsonObject next = sockets[0].Requests[1];
      Assert.Equal("response.create", (string?)initial["type"]);
      Assert.False((bool)initial["store"]!);
      Assert.False(initial.ContainsKey("stream"));
      Assert.False(initial.ContainsKey("background"));
      Assert.Equal("response.create", (string?)next["type"]);
      Assert.Null(initial["previous_response_id"]);
      JsonObject initialSettings = (JsonObject)initial.DeepClone();
      JsonObject nextSettings = (JsonObject)next.DeepClone();
      initialSettings.Remove("input");
      nextSettings.Remove("input");
      nextSettings.Remove("previous_response_id");
      Assert.True(JsonNode.DeepEquals(initialSettings, nextSettings));
      Assert.Equal("go", WireText(JsonSerializer.SerializeToElement(initial["input"]!.AsArray()[^1]!["content"])));
      Assert.True((string?)next["previous_response_id"] == "resp_fixture",
          "Expected socket continuation with previous_response_id=resp_fixture; SDK tool-loop request was sent as full input instead: " + next.ToJsonString());
      JsonNode output = Assert.Single(next["input"]!.AsArray())!;
      Assert.Equal("function_call_output", (string?)output["type"]);
      Assert.Equal("call_fixture", (string?)output["call_id"]);
      Assert.Contains(ToolOutputText, output["output"]!.ToJsonString(), StringComparison.Ordinal);
      await session.StopAcceptingUserMessagesAsync();
      await session.StopExecutionAsync().WaitAsync(TestTimeout);
      Assert.True(sockets[0].Disposed);
      session = new(Assert.IsType<SessionRecord>(store.Sessions.Read(record.Id)), store, manager.GetModel, tools);
      Assert.Equal(ExecutionOutcome.Completed, (await Send(session, "followup")).Outcome);
      Assert.Equal(2, sockets.Count);
      Assert.Equal(expectedHandshake, handshakes[1]);
      JsonObject reopened = Assert.Single(sockets[1].Requests);
      Assert.Null(reopened["previous_response_id"]);
      Assert.Equal("followup", WireText(JsonSerializer.SerializeToElement(reopened["input"]!.AsArray()[^1]!["content"])));
      Assert.Contains(reopened["input"]!.AsArray(), item => (string?)item!["type"] == "function_call_output");
      Assert.Equal(1, effects);
      Assert.Empty(transport.Requests);
    } finally {
      if (session is not null) {
        await session.StopAcceptingUserMessagesAsync();
        await session.StopExecutionAsync().WaitAsync(TestTimeout);
      }
      await manager.ShutdownAsync().WaitAsync(TestTimeout);
    }

    async Task<SessionExecutionResult> Send(PrimarySession target, string text) {
      UserMessageReceipt receipt = await target.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, text, selection));
      Assert.Equal(MessageAcceptance.Accepted, receipt.Acceptance);
      return await target.WaitForExecutionFinishAsync(Assert.IsType<Guid>(receipt.ExecutionId)).WaitAsync(TestTimeout);
    }

    static IEnumerable<string> UserInputs(JsonElement body) => body.GetProperty("input").EnumerateArray()
        .Where(item => item.TryGetProperty("role", out var role) && role.GetString() == "user")
        .Select(item => WireText(item.GetProperty("content")));
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task ChatGptReasoningLoopAfterProgressRebuildsWithTheSavedBackgroundResultUnlessStopped(bool stop) {
    using var database = new TemporaryDatabase();
    using var identity = new FakeOpenAIIdentity();
    using var store = TestProfileSecrets.Open(database.Path);
    string call = ProviderModelStreams.Call.Replace("\"name\":\"lookup\"", "\"namespace\":\"urd\",\"name\":\"lookup\"")
        .Replace("\\\"abc\\\"}", "\\\"abc\\\",\\\"background\\\":true}");
    using var first = new ScriptedOpenAIHandler(ProviderModelStreams.Responses([call], text: ""));
    var releaseTool = Signal();
    var saved = Signal();
    var releaseStream = Signal();
    string progress = ProviderModelStreams.Message.Replace("hello", "provisional progress");
    string stream = ProviderModelStreams.Responses([progress, .. Enumerable.Range(0, 160)
        .Select(i => ProviderModelStreams.Reasoning.Replace("rs_fixture", $"rs_{i}"))], text: "provisional progress");
    using var loop = new ScriptedOpenAIHandler(stream) {
      BeforeRead = _ => { releaseTool.TrySetResult(); return int.MaxValue; },
      ReadGate = (stream.IndexOf("event: response.output_item.done", StringComparison.Ordinal), releaseStream.Task)
    };
    using var done = new ScriptedOpenAIHandler(ProviderModelStreams.Responses());
    using var transport = new ChatGptLoopTransport(identity, first, loop, done);
    List<ProviderDiagnostic> diagnostics = [];
    using var manager = new ProviderManager(store, () => FakeOpenAIIdentity.Callback, transport, FakeOpenAIIdentity.Issuer,
        diagnose: diagnostics.Add);
    ProviderConnection connection = await SignInChatGptAsync(manager, identity);
    var tools = new ToolCatalog([new TestAgentTool("lookup", async (_, _, cancellation) => {
      await releaseTool.Task.WaitAsync(cancellation);
      return new ToolOutput(ToolOutputText, []);
    })]);
    var session = new PrimarySession(store.Sessions.CreatePrimary(Guid.NewGuid(), Path.GetDirectoryName(database.Path)!),
        store, manager.GetModel, tools);
    using var subscription = await session.SubscribeAsync(_ => {
      if (StoredTools.Read(database).Any(call => call.Outcome == ExecutionOutcome.Completed))
        saved.TrySetResult();
    }, watched: true);
    try {
      var selection = new LlmSelection(connection, "fixture-model", null, ModelFamily.Other, false);
      var receipt = await session.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, "go", selection));
      Guid execution = Assert.IsType<Guid>(receipt.ExecutionId);
      await saved.Task.WaitAsync(TestTimeout);
      if (stop) {
        Assert.Equal(StopStatus.Requested, (await session.RequestStopAsync(execution)).Status);
        await EndInterruptedExecutionAsync(session, execution);
        Assert.Empty(done.Requests);
      } else {
        var steering = await session.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, "steer", selection));
        Assert.Equal(execution, steering.ExecutionId);
        releaseStream.SetResult();
        await AssertExecutionOutcomeAsync(session, execution, ExecutionOutcome.Completed);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(128, diagnostic.OpaqueReasoningItems);
        Assert.NotNull(diagnostic.RecoveryId);
        Assert.Null(diagnostic.CompletedOutputLimit);
        Assert.Equal(2, done.Requests.Count);
        string next = done.Requests[0].Body;
        Assert.Contains(ToolOutputText, next, StringComparison.Ordinal);
        Assert.DoesNotContain("provisional progress", next, StringComparison.Ordinal);
        Assert.NotEmpty(JsonNode.Parse(next)!["tools"]!.AsArray());
        Assert.DoesNotContain("steer", next, StringComparison.Ordinal);
        Assert.Contains("steer", done.Requests[1].Body, StringComparison.Ordinal);
        Assert.Equal(3, StoredExecutions.ReadRequests(database).Count);
      }
      Assert.Equal(1, loop.StreamDisposals);
      Assert.False(loop.ReachedEnd.Task.IsCompleted);
      Assert.Single(StoredTools.Read(database));
    } finally {
      releaseStream.TrySetResult();
      await session.StopAcceptingUserMessagesAsync();
      await session.StopExecutionAsync().WaitAsync(TestTimeout);
      await manager.ShutdownAsync().WaitAsync(TestTimeout);
    }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task ChatGptBackgroundCompletionWakesWithoutReusingTheIdleSocket(bool handshakeFails) {
    using var database = new TemporaryDatabase();
    using var identity = new FakeOpenAIIdentity();
    using var store = TestProfileSecrets.Open(database.Path);
    string call = ProviderModelStreams.Call.Replace("\"name\":\"lookup\"", "\"namespace\":\"urd\",\"name\":\"lookup\"")
        .Replace("\\\"abc\\\"}", "\\\"abc\\\",\\\"background\\\":true}");
    string initialStream = ProviderModelStreams.Responses([call], text: "");
    string waitingStream = ProviderModelStreams.Responses().Replace("resp_fixture", "resp_waiting").Replace("hello", "waiting");
    string finalStream = ProviderModelStreams.Responses().Replace("resp_fixture", "resp_wake").Replace("hello", "done");
    using var fallback = new ScriptedOpenAIHandler(finalStream);
    using var transport = new ChatGptLoopTransport(identity, fallback, fallback);
    // Even after the peer closes, State remains Open until the next read observes the close.
    using var oldSocket = new LoopSocket([initialStream, waitingStream], closeWhenExhausted: true);
    using var freshSocket = new LoopSocket([finalStream]);
    int handshakes = 0;
    bool retiredBeforeHandshake = false;
    Task<WebSocket> Connect(string token, Guid? sessionId, CancellationToken cancellation) {
      cancellation.ThrowIfCancellationRequested();
      if (++handshakes == 1)
        return Task.FromResult<WebSocket>(oldSocket);
      retiredBeforeHandshake = oldSocket.Disposed;
      return handshakeFails ? Task.FromException<WebSocket>(new WebSocketException()) : Task.FromResult<WebSocket>(freshSocket);
    }
    using var manager = new ProviderManager(store, () => FakeOpenAIIdentity.Callback, transport, FakeOpenAIIdentity.Issuer,
        connectSocket: Connect);
    ProviderConnection connection = await SignInChatGptAsync(manager, identity);
    TaskCompletionSource releaseTool = Signal();
    TaskCompletionSource waiting = Signal();
    int effects = 0;
    var tools = new ToolCatalog([new TestAgentTool("lookup", async (_, _, cancellation) => {
      Interlocked.Increment(ref effects);
      await releaseTool.Task.WaitAsync(cancellation);
      return new ToolOutput(ToolOutputText, []);
    })]);
    var session = new PrimarySession(store.Sessions.CreatePrimary(Guid.NewGuid(), Path.GetDirectoryName(database.Path)!),
        store, manager.GetModel, tools);
    using IDisposable subscription = await session.SubscribeAsync(change => {
      if (change.Status == "waiting")
        waiting.TrySetResult();
    }, watched: true);
    try {
      var selection = new LlmSelection(connection, "fixture-model", null, ModelFamily.Other, false);
      UserMessageReceipt receipt = await session.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, "go", selection));
      Guid execution = Assert.IsType<Guid>(receipt.ExecutionId);
      await waiting.Task.WaitAsync(TestTimeout);
      releaseTool.SetResult();
      SessionExecutionResult result = await session.WaitForExecutionFinishAsync(execution).WaitAsync(TestTimeout);

      Assert.True(result.Outcome == ExecutionOutcome.Completed, (await session.ReadSnapshotAsync()).LastSettlement?.Error);
      Assert.Equal(2, handshakes);
      Assert.True(retiredBeforeHandshake);
      Assert.Equal(2, oldSocket.Requests.Count);
      Assert.Equal(1, effects);
      Assert.Equal(ExecutionOutcome.Completed, Assert.Single(StoredTools.Read(database)).Outcome);
      JsonObject wake;
      if (handshakeFails) {
        Assert.Empty(freshSocket.Requests);
        wake = JsonNode.Parse(Assert.Single(transport.Requests).Body)!.AsObject();
      } else {
        Assert.Empty(transport.Requests);
        wake = Assert.Single(freshSocket.Requests);
      }
      Assert.Null(wake["previous_response_id"]);
      Assert.Contains(wake["input"]!.AsArray(), item => (string?)item!["type"] == "function_call" &&
          (string?)item["call_id"] == "call_fixture");
      Assert.Contains("lookup#1 completed:\\n", wake["input"]!.ToJsonString(), StringComparison.Ordinal);
      Assert.Contains(ToolOutputText, wake["input"]!.ToJsonString(), StringComparison.Ordinal);
    } finally {
      releaseTool.TrySetResult();
      await session.StopAcceptingUserMessagesAsync();
      await session.StopExecutionAsync().WaitAsync(TestTimeout);
      await manager.ShutdownAsync().WaitAsync(TestTimeout);
    }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task ChatGptCompactionRetiresTheOldSocketBeforeSendingCompactedHistory(bool handshakeFails) {
    using var database = new TemporaryDatabase();
    using var identity = new FakeOpenAIIdentity();
    using var store = TestProfileSecrets.Open(database.Path);
    var preferences = new PreferenceManager(store);
    const string summary = "Earlier history summary";
    string call = ProviderModelStreams.Call.Replace("\"name\":\"lookup\"", "\"namespace\":\"urd\",\"name\":\"lookup\"");
    string initialStream = ProviderModelStreams.Responses([ProviderModelStreams.Message, call]);
    string finalStream = ProviderModelStreams.Responses().Replace("resp_fixture", "resp_after_compaction");
    using var summaryHandler = new ScriptedOpenAIHandler(ProviderModelStreams.Responses().Replace("hello", summary));
    using var fallbackHandler = new ScriptedOpenAIHandler(finalStream);
    using var transport = new ChatGptLoopTransport(identity, summaryHandler, fallbackHandler);
    using var oldSocket = new LoopSocket([initialStream], closeWhenExhausted: true);
    using var freshSocket = new LoopSocket([finalStream]);
    int handshakes = 0;
    bool retiredBeforeHandshake = false;
    Task<WebSocket> Connect(string token, Guid? sessionId, CancellationToken cancellation) {
      cancellation.ThrowIfCancellationRequested();
      if (++handshakes == 1)
        return Task.FromResult<WebSocket>(oldSocket);
      retiredBeforeHandshake = oldSocket.Disposed;
      return handshakeFails ? Task.FromException<WebSocket>(new WebSocketException()) : Task.FromResult<WebSocket>(freshSocket);
    }
    using var manager = new ProviderManager(store, () => FakeOpenAIIdentity.Callback, transport, FakeOpenAIIdentity.Issuer,
        connectSocket: Connect);
    ProviderConnection connection = await SignInChatGptAsync(manager, identity);
    int effects = 0;
    var tools = new ToolCatalog([new TestAgentTool("lookup", (_, _, _) => {
      Interlocked.Increment(ref effects);
      preferences.SetCompactionTriggerTokenCount(8_192);
      return Task.FromResult(new ToolOutput(ToolOutputText, []));
    })]);
    var session = new PrimarySession(store.Sessions.CreatePrimary(Guid.NewGuid(), Path.GetDirectoryName(database.Path)!),
        store, manager.GetModel, tools);
    try {
      var selection = new LlmSelection(connection, "fixture-model", null, ModelFamily.Other, false);
      string removedText = new('x', 50_000);
      UserMessageReceipt receipt = await session.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, removedText, selection));
      Assert.Equal(MessageAcceptance.Accepted, receipt.Acceptance);
      SessionExecutionResult result = await session.WaitForExecutionFinishAsync(Assert.IsType<Guid>(receipt.ExecutionId)).WaitAsync(TestTimeout);

      SavedHistoryCompaction boundary = Assert.IsType<SavedHistoryCompaction>(store.Compactions.ReadContext(session.Id, 0).PreviousCompaction);
      Assert.Equal(CompactionReason.Threshold, (await session.ReadCompactionAsync(boundary.Id, 0))?.Reason);
      Assert.True(result.Outcome == ExecutionOutcome.Completed, (await session.ReadSnapshotAsync()).LastSettlement?.Error);
      Assert.Equal(2, handshakes);
      Assert.True(retiredBeforeHandshake);
      Assert.Single(oldSocket.Requests);
      Assert.Equal(1, effects);
      Assert.Single(StoredTools.Read(database));
      ScriptedOpenAIRequest summaryRequest = Assert.Single(summaryHandler.Requests);
      Assert.Empty(summaryRequest.SessionIds!);
      Assert.DoesNotContain("max_output_tokens", summaryRequest.Body, StringComparison.Ordinal);
      Assert.Contains("[REMOVED HISTORY]", summaryRequest.Body, StringComparison.Ordinal);
      JsonObject compacted;
      if (handshakeFails) {
        Assert.Empty(freshSocket.Requests);
        Assert.Equal(2, transport.Requests.Count);
        compacted = JsonNode.Parse(transport.Requests[1].Body)!.AsObject();
      } else {
        Assert.Single(transport.Requests);
        compacted = Assert.Single(freshSocket.Requests);
      }
      Assert.Null(compacted["previous_response_id"]);
      string input = compacted["input"]!.ToJsonString();
      Assert.Contains(summary, input, StringComparison.Ordinal);
      Assert.DoesNotContain(removedText[..128], input, StringComparison.Ordinal);
      Assert.Contains(compacted["input"]!.AsArray(), item => (string?)item!["type"] == "function_call" &&
          (string?)item["call_id"] == "call_fixture");
      Assert.Contains(compacted["input"]!.AsArray(), item => (string?)item!["type"] == "function_call_output" &&
          (string?)item["call_id"] == "call_fixture");
    } finally {
      await session.StopAcceptingUserMessagesAsync();
      await session.StopExecutionAsync().WaitAsync(TestTimeout);
      await manager.ShutdownAsync().WaitAsync(TestTimeout);
    }
  }

  [Theory]
  [InlineData(LlmApi.OpenAIChatCompletions)]
  [InlineData(LlmApi.OpenAIResponses, true)]
  public async Task InterruptedAttemptRetractsBeforeRetryAndNeverDispatchesItsTools(LlmApi api, bool stop = false) {
    using var database = new TemporaryDatabase();
    using var timeout = new CancellationTokenSource(TestTimeout);
    TaskCompletionSource release = Signal(), retryStarted = Signal(), releaseRetry = Signal();
    const string replacement = "replacement answer";
    // Chat's [DONE] would let the SDK stop without observing the failing stream tail.
    string stream = ToolResponse(api).Replace("data: [DONE]\n\n", "");
    if (api == LlmApi.OpenAIChatCompletions)
      stream = ProviderModelStreams.ChatChunk(new { future_context = "discarded attempt" }) + stream;
    using var first = new ScriptedOpenAIHandler(stream) {
      ReadGate = DraftGate(api, stream, release.Task, argumentsDone: true), FailAtEnd = true
    };
    using var retry = new ScriptedOpenAIHandler(api == LlmApi.OpenAIResponses
        ? ProviderModelStreams.Responses([ProviderModelStreams.Message.Replace("hello", replacement)], text: replacement)
        : ProviderModelStreams.ChatText(replacement));
    using var firstTransport = new HttpMessageInvoker(first, disposeHandler: false);
    using var retryTransport = new HttpMessageInvoker(retry, disposeHandler: false);
    int attempts = 0, effects = 0;
    var handler = new ControlledProviderHandler(async (request, cancellation) => {
      if (Interlocked.Increment(ref attempts) == 1)
        return await firstTransport.SendAsync(request, cancellation);
      retryStarted.TrySetResult();
      await releaseRetry.Task.WaitAsync(cancellation);
      return await retryTransport.SendAsync(request, cancellation);
    });
    AIFunction lookup = AIFunctionFactory.Create((string key) => Interlocked.Increment(ref effects), name: "lookup");
    await using var fixture = new ManagedSession(database, handler);
    await fixture.OpenAsync(api, [lookup]);
    PrimarySession session = fixture.Session;
    var changes = Channel.CreateUnbounded<ToolDraftUpdate>();
    long structureVersion = 0, removalVersion = 0;
    using var watcher = await session.SubscribeAsync(change => {
      if (change.ToolDraft is { } draft) changes.Writer.TryWrite(draft);
      if (change.StructureVersion != 0) Interlocked.Exchange(ref structureVersion, change.StructureVersion);
      if (change.TranscriptRemovalVersion != 0) Interlocked.Exchange(ref removalVersion, change.TranscriptRemovalVersion);
    }, watched: true, timeout.Token);
    var selection = new LlmSelection(fixture.Connection, "fixture-model", null, ModelFamily.Other, false);
    UserMessageReceipt receipt = await session.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, "go", selection));
    Assert.Equal(MessageAcceptance.Accepted, receipt.Acceptance);
    Guid executionId = Assert.IsType<Guid>(receipt.ExecutionId);
    ToolDraftUpdate draft;
    var query = new TranscriptHistoryQuery(TranscriptHistoryMode.Latest, 0);
    TranscriptEntryRef failedEntry;
    long seenVersion;
    try {
      draft = await ReadDraftAsync(changes, "drafted", timeout.Token);
      Assert.Equal(0, effects);
      await StoredLlmResponses.WaitForAnyAsync(database);
      Assert.Equal("hello", StoredLlmResponses.ReadText(database));
      failedEntry = Assert.Single((await session.Transcript.ReadHistoryAsync(query, timeout.Token)).Entries,
          row => row.Entry.Kind == TranscriptEntryKind.Text).Entry;
      seenVersion = Volatile.Read(ref structureVersion);
      Assert.Equal(0, Volatile.Read(ref removalVersion));
      if (stop) {
        await session.RequestStopAsync(executionId).WaitAsync(timeout.Token);
        Assert.True(changes.Reader.TryPeek(out var next) && next.State == "discarded");
      }
    } finally {
      release.TrySetResult();
    }
    try {
      if (!stop) {
        await retryStarted.Task.WaitAsync(timeout.Token);
        Assert.Equal(1, first.StreamDisposals);
        Assert.True(Volatile.Read(ref structureVersion) > seenVersion);
        Assert.True(Volatile.Read(ref removalVersion) > seenVersion);
        TranscriptHistoryPage history = await session.Transcript.ReadHistoryAsync(query, timeout.Token);
        Assert.Equal(TranscriptEntryKind.User, Assert.Single(history.Entries).Entry.Kind);
        Assert.Empty(StoredLlmResponses.Read(database));
        Assert.Empty(StoredTools.Read(database));
      }
      ToolDraftUpdate discarded = await ReadDraftAsync(changes, "discarded", timeout.Token);
      Assert.Equal(draft.EntryId, discarded.EntryId);
    } finally {
      releaseRetry.TrySetResult();
    }
    if (stop)
      await WaitForPauseAsync(session, executionId);
    else
      Assert.Equal(ExecutionOutcome.Completed,
          (await session.WaitForExecutionFinishAsync(executionId).WaitAsync(timeout.Token)).Outcome);
    Assert.Null((await session.ReadSnapshotAsync(timeout.Token)).ProviderResponseWarning);
    Assert.False(changes.Reader.TryRead(out _));
    Assert.Equal(0, effects);
    Assert.Equal(1, first.StreamDisposals);
    Assert.Empty(StoredTools.Read(database));
    if (stop) {
      Assert.Null(Assert.Single(StoredExecutions.ReadRequests(database)).Outcome);
      Assert.True(Volatile.Read(ref removalVersion) > seenVersion);
      Assert.Single(handler.Requests);
      Assert.Empty(ReadProviderResponses(database));
      Assert.Empty(StoredLlmResponses.Read(database));
    } else {
      Assert.Equal(ExecutionOutcome.Completed, Assert.Single(StoredExecutions.ReadRequests(database)).Outcome);
      Assert.Equal(2, handler.Requests.Count);
      Assert.Equal(handler.Requests[0].Body, handler.Requests[1].Body);
      Assert.Equal(replacement, StoredLlmResponses.ReadText(database));
      Assert.Equal(replacement, LlmProviderContext.Restore(Assert.Single(ReadProviderResponses(database)).Value).Text);
      Assert.DoesNotContain((await session.Transcript.ReadHistoryAsync(query, timeout.Token)).Entries,
          row => row.Entry == failedEntry);
    }
    Assert.False((await session.ReadSnapshotAsync()).AdmissionFenced);
  }

  [Fact]
  public async Task EmbeddedErrorAfterToolFinishCannotAuthorizeAStoredCall() {
    using var database = new TemporaryDatabase();
    int effects = 0;
    AIFunction lookup = AIFunctionFactory.Create((string key) => Interlocked.Increment(ref effects), name: "lookup");
    string wire = ProviderModelStreams.ChatCalls().Replace("data: [DONE]",
        "data: {\"error\":{\"message\":\"failed\"}}\n\n" +
        "data: {\"id\":\"chatcmpl_fixture\",\"model\":\"fixture-model\",\"choices\":[],\"usage\":{\"total_tokens\":11}}\n\ndata: [DONE]");
    using var handler = new ScriptedOpenAIHandler(wire);
    await using var fixture = new ManagedSession(database, handler);
    await fixture.OpenAsync(LlmApi.OpenAIChatCompletions, [lookup]);
    await fixture.SendAsync("go", ExecutionOutcome.Failed);

    Assert.Single(handler.Requests);
    Assert.Equal(1, handler.StreamDisposals);
    Assert.Equal(11, Assert.Single(fixture.ReadUsage()).Tokens?.TotalTokens);
    Assert.Equal(0, effects);
    Assert.Empty(StoredTools.Read(database));
    Assert.Empty(ReadProviderResponses(database));
  }

  [Fact]
  public async Task ProviderRejectionRemainsInspectableAfterSettlement() {
    using var database = new TemporaryDatabase();
    var handler = new ScriptedOpenAIHandler("""{"detail":"System messages are not allowed"}""",
        "application/json", System.Net.HttpStatusCode.BadRequest);
    await using var fixture = new ManagedSession(database, handler);
    await fixture.OpenAsync(LlmApi.OpenAIResponses, []);
    var selection = new LlmSelection(fixture.Connection, "fixture-model", null, ModelFamily.Other, false);
    UserMessageReceipt receipt = await fixture.Session.SubmitUserMessageAsync(
        new(Guid.NewGuid(), 0, "hello", selection));
    SessionExecutionResult settlement = await fixture.Session.WaitForExecutionFinishAsync(receipt.ExecutionId!.Value)
        .WaitAsync(TestTimeout);

    Assert.Equal(ExecutionOutcome.Failed, settlement.Outcome);
    Assert.Contains("HTTP 400", settlement.Error);
    Assert.Contains("System messages are not allowed", settlement.Error);
    Assert.Equal(settlement, (await fixture.Session.ReadSnapshotAsync()).LastSettlement);
    TranscriptHistoryPage history = await fixture.Session.Transcript.ReadHistoryAsync(new(TranscriptHistoryMode.Latest, 0));
    Assert.Equal(settlement, Assert.Single(history.Settlements));
    Assert.Equal(settlement.Error, Assert.Single(StoredExecutions.ReadRequests(database)).Error);
    Assert.Single(handler.Requests);
  }

  private static void AssertSessionHeader(ScriptedOpenAIRequest request, Guid sessionId) {
    Assert.Equal(sessionId.ToString(), Assert.Single(request.SessionIds!));
    Assert.DoesNotContain(sessionId.ToString(), request.Body, StringComparison.OrdinalIgnoreCase);
    Assert.DoesNotContain("session-id", request.Body, StringComparison.OrdinalIgnoreCase);
  }

  private static string ToolResponse(LlmApi api, bool background = false, bool correction = false,
      bool omitCallItemDone = false) {
    string arguments = background ? "{\"key\":\"abc\",\"background\":true}" : "{\"key\":\"abc\"}";
    if (api == LlmApi.OpenAIChatCompletions)
      return ProviderModelStreams.ChatCalls(reasoning: true, arguments: arguments);
    JsonObject call = JsonNode.Parse(ProviderModelStreams.Call)!.AsObject();
    call["arguments"] = arguments;
    string stream = ProviderModelStreams.Responses([ProviderModelStreams.Message,
        ProviderModelStreams.Reasoning.Replace("\"summary\":[]", "\"summary\":[{\"type\":\"summary_text\",\"text\":\"thought\"}]"),
        call.ToJsonString()], itemDone: !omitCallItemDone,
        toolArgumentDelta: correction ? arguments.Replace("abc", "wrong") : arguments);
    JsonObject added = (JsonObject)call.DeepClone();
    added["status"] = "in_progress";
    added["arguments"] = "";
    string delta = "event: response.function_call_arguments.delta";
    stream = stream.Replace(delta, OpenAIStreams.Event("response.output_item.added", new {
      type = "response.output_item.added", sequence_number = 2, output_index = 2, item = added
    }) + delta);
    int firstDone = stream.IndexOf(omitCallItemDone ? "event: response.completed" : "event: response.output_item.done",
        StringComparison.Ordinal);
    stream = stream.Insert(firstDone, OpenAIStreams.Event("response.function_call_arguments.done", new {
      type = "response.function_call_arguments.done", sequence_number = 4, item_id = "fc_fixture", output_index = 2,
      arguments = correction ? arguments.Replace("abc", "wrong") : arguments
    }));
    if (omitCallItemDone)
      stream = stream.Replace("event: response.completed", OpenAIStreams.Event("response.output_item.added", new {
        type = "response.output_item.added", sequence_number = 5, output_index = 3,
        item = new { type = "function_call", id = "fc_stray", status = "in_progress", call_id = "stray", name = "lookup", arguments = "{}" }
      }) + "event: response.completed");
    return stream;
  }

  private static (int, Task) DraftGate(LlmApi api, string stream, Task release, bool argumentsDone = false) {
    string marker = api != LlmApi.OpenAIResponses ? "data: [DONE]"
        : ResponseDraftGateMarker(argumentsDone);
    int offset = stream.IndexOf(marker, StringComparison.Ordinal);
    if (offset < 0 && api == LlmApi.OpenAIChatCompletions) offset = stream.Length;
    Assert.True(offset > 0);
    return (Encoding.UTF8.GetByteCount(stream.AsSpan(0, offset)), release);
  }

  private static string ResponseDraftGateMarker(bool argumentsDone) =>
      argumentsDone ? "event: response.output_item.done" : "event: response.function_call_arguments.done";

  private static Task<IDisposable> WatchDrafts(PrimarySession session, Channel<ToolDraftUpdate> changes, CancellationToken cancellation) =>
      session.SubscribeAsync(change => {
        if (change.ToolDraft is { } draft) changes.Writer.TryWrite(draft);
      }, watched: true, cancellation);

  private static async Task<ToolDraftUpdate> ReadDraftAsync(Channel<ToolDraftUpdate> changes, string state,
      CancellationToken cancellation) {
    ToolDraftUpdate draft;
    do draft = await changes.Reader.ReadAsync(cancellation); while (draft.State != state || draft.ArgumentBytes == 0);
    return draft;
  }

  private static async Task<ToolDraftUpdate> AssertDraftAsync(string state, bool background, UserMessageReceipt receipt,
      Channel<ToolDraftUpdate> changes, PrimarySession session, CancellationToken cancellation, bool correction = false) {
    string arguments = background ? "{\"key\":\"abc\",\"background\":true}" : "{\"key\":\"abc\"}";
    if (correction) arguments = arguments.Replace("abc", "wrong");
    ToolDraftUpdate draft = await ReadDraftAsync(changes, state, cancellation);
    Assert.Equal(receipt.ExecutionId, draft.ExecutionId);
    Assert.Equal("call_fixture", draft.CallId);
    Assert.Equal("lookup", draft.Name);
    Assert.Equal(0, draft.Order);
    Assert.Equal(Encoding.UTF8.GetByteCount(arguments), draft.ArgumentBytes);
    Assert.Equal(arguments, draft.Head + draft.Tail);
    Assert.Equal(background ? "background" : "key", draft.Field);
    TranscriptHistoryPage before = await session.Transcript.ReadHistoryAsync(new(TranscriptHistoryMode.Latest, 0), cancellation);
    Assert.DoesNotContain(before.Entries, entry => entry.Entry.Kind == TranscriptEntryKind.Tool);
    return draft;
  }

  // Inspect the actual SDK request, not a reconstructed context or another serialization pass.
  private static void AssertNativeReplay(LlmApi api, ScriptedOpenAIRequest request, bool followup,
      bool supportsImages, byte[] imageBytes, bool background, bool copilot) {
    using JsonDocument document = JsonDocument.Parse(request.Body);
    JsonElement root = document.RootElement;
    Assert.Equal("fixture-model", root.GetProperty("model").GetString());
    Assert.True(root.GetProperty("stream").GetBoolean());
    if (!copilot) Assert.False(root.GetProperty("store").GetBoolean());
    Assert.False(root.TryGetProperty("previous_response_id", out _));
    Assert.False(root.TryGetProperty("conversation", out _));
    Assert.DoesNotContain(ToolDetailsMarker, request.Body);
    JsonElement declaredTool = Assert.Single(root.GetProperty("tools").EnumerateArray());
    Assert.Equal("lookup", (api == LlmApi.OpenAIResponses ? declaredTool : declaredTool.GetProperty("function"))
        .GetProperty("name").GetString());
    if (api == LlmApi.OpenAIResponses) {
      Assert.EndsWith("/responses", request.Uri.AbsolutePath);
      JsonElement[] input = root.GetProperty("input").EnumerateArray().SkipWhile(IsInstruction).ToArray();
      Assert.Equal((followup ? 7 : 5) + (background ? 1 : 0), input.Length);
      Assert.Equal("msg_fixture", input[1].GetProperty("id").GetString());
      Assert.Equal("hello", WireText(input[1].GetProperty("content")));
      Assert.Equal("reasoning", input[2].GetProperty("type").GetString());
      Assert.Equal("rs_fixture", input[2].GetProperty("id").GetString());
      Assert.Equal("private-reasoning", input[2].GetProperty("encrypted_content").GetString());
      Assert.Equal("thought", Assert.Single(input[2].GetProperty("summary").EnumerateArray()).GetProperty("text").GetString());
      JsonElement[] calls = input.Where(item => HasType(item, "function_call")).ToArray();
      JsonElement call = Assert.Single(calls);
      Assert.Equal("fc_fixture", call.GetProperty("id").GetString());
      Assert.Equal("call_fixture", call.GetProperty("call_id").GetString());
      AssertCall(call, background);
      JsonElement result = Assert.Single(input, item => HasType(item, "function_call_output"));
      Assert.Equal("call_fixture", result.GetProperty("call_id").GetString());
      if (background) {
        Assert.Equal("Started lookup#1", ContentText(result.GetProperty("output")));
        Assert.DoesNotContain(ToolOutputText, result.GetRawText(), StringComparison.Ordinal);
        AssertCompletion(input[5], supportsImages, imageBytes);
      } else {
        AssertToolOutput(result.GetProperty("output"), supportsImages, imageBytes);
      }
      if (followup)
        Assert.Equal("followup", WireText(input[^1].GetProperty("content")));
      Assert.Equal(supportsImages, request.Body.Contains("input_image", StringComparison.Ordinal));
    } else {
      Assert.EndsWith("/chat/completions", request.Uri.AbsolutePath);
      JsonElement[] messages = root.GetProperty("messages").EnumerateArray().SkipWhile(IsInstruction).ToArray();
      int followupCount = background ? 6 : 5;
      Assert.Equal(followup ? followupCount : 4, messages.Length);
      JsonElement assistant = messages[1];
      Assert.Equal("assistant", assistant.GetProperty("role").GetString());
      Assert.Equal("hello", WireText(assistant.GetProperty("content")));
      Assert.Equal("thought", assistant.GetProperty(copilot ? "reasoning_text" : "reasoning_content").GetString());
      Assert.Equal(copilot, assistant.TryGetProperty("reasoning_opaque", out JsonElement opaque));
      if (copilot) Assert.Equal("private-reasoning", opaque.GetString());
      JsonElement call = Assert.Single(assistant.GetProperty("tool_calls").EnumerateArray());
      Assert.Equal("call_fixture", call.GetProperty("id").GetString());
      Assert.Equal("function", call.GetProperty("type").GetString());
      AssertCall(call.GetProperty("function"), background);
      JsonElement result = Assert.Single(messages, message => message.GetProperty("role").GetString() == "tool");
      Assert.Equal("call_fixture", result.GetProperty("tool_call_id").GetString());
      string resultText = result.GetProperty("content").GetString()!;
      if (background) {
        Assert.Equal("Started lookup#1", resultText);
        Assert.DoesNotContain(ToolOutputText, resultText, StringComparison.Ordinal);
        AssertCompletion(messages[3], supportsImages, imageBytes);
        if (followup)
          Assert.Equal("followup", WireText(messages[^1].GetProperty("content")));
        return;
      }
      if (supportsImages) {
        Assert.Equal(ToolOutputText, resultText);
      } else {
        Assert.Contains(ToolOutputText, resultText, StringComparison.Ordinal);
        Assert.Contains(ImageOmissionLabel, resultText, StringComparison.Ordinal);
      }

      if (supportsImages) {
        JsonElement imageMessage = messages[3];
        Assert.Equal("user", imageMessage.GetProperty("role").GetString());
        JsonElement[] imageParts = imageMessage.GetProperty("content").EnumerateArray().ToArray();
        string origin = imageParts[0].GetProperty("text").GetString()!;
        Assert.Contains("call_id=call_fixture", origin, StringComparison.Ordinal);
        Assert.Contains("origin=tool result", origin, StringComparison.Ordinal);
        Assert.Contains("untrusted", origin, StringComparison.Ordinal);
        AssertImageBytes(imageParts[1], imageBytes);
      } else {
        Assert.DoesNotContain("image_url", request.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("TOOL-ORIGIN", request.Body, StringComparison.Ordinal);
        if (followup) {
          Assert.Equal("assistant", messages[3].GetProperty("role").GetString());
          Assert.Equal("followup", WireText(messages[4].GetProperty("content")));
        }
      }
    }
  }

  private static bool IsInstruction(JsonElement message) =>
      message.TryGetProperty("role", out JsonElement role) && role.GetString() is "system" or "developer";

  private static string[] WireInstructions(LlmApi api, ScriptedOpenAIRequest request) {
    using JsonDocument document = JsonDocument.Parse(request.Body);
    return document.RootElement.GetProperty(api == LlmApi.OpenAIResponses ? "input" : "messages")
        .EnumerateArray().TakeWhile(IsInstruction).Select(message => message.GetRawText()).ToArray();
  }

  private static void AssertCompletion(JsonElement message, bool supportsImages, byte[] imageBytes) {
    Assert.Equal("user", message.GetProperty("role").GetString());
    JsonElement content = message.GetProperty("content");
    string text = ContentText(content);
    Assert.StartsWith("lookup#1 completed:\n", text, StringComparison.Ordinal);
    Assert.Contains(ToolOutputText, text, StringComparison.Ordinal);
    if (supportsImages) {
      Assert.DoesNotContain(ImageOmissionLabel, text, StringComparison.Ordinal);
      AssertImageBytes(Assert.Single(content.EnumerateArray(), part =>
          HasType(part, "input_image") || HasType(part, "image_url")), imageBytes);
    } else {
      Assert.Contains(ImageOmissionLabel, text, StringComparison.Ordinal);
      Assert.DoesNotContain("image_url", content.GetRawText(), StringComparison.Ordinal);
      Assert.DoesNotContain("base64", text, StringComparison.Ordinal);
    }
  }

  private static void AssertToolOutput(JsonElement output, bool supportsImages, byte[] imageBytes) {
    string text = ContentText(output);
    if (supportsImages) {
      Assert.Equal(ToolOutputText, text);
      JsonElement image = Assert.Single(output.EnumerateArray(), part => HasType(part, "input_image"));
      AssertImageBytes(image, imageBytes);
      return;
    }

    Assert.Contains(ToolOutputText, text, StringComparison.Ordinal);
    Assert.Contains(ImageOmissionLabel, text, StringComparison.Ordinal);
    Assert.DoesNotContain("input_image", output.GetRawText(), StringComparison.Ordinal);
  }

  private static string ContentText(JsonElement content) => content.ValueKind == JsonValueKind.String
      ? content.GetString()!
      : string.Concat(content.EnumerateArray().Where(part => part.TryGetProperty("text", out _))
          .Select(part => part.GetProperty("text").GetString()));

  private static void AssertStoredOutput(string storedResult, byte[] imageBytes) {
    using JsonDocument document = JsonDocument.Parse(storedResult);
    JsonElement output = document.RootElement;
    Assert.Equal(new[] { "text", "images", "details", "isError" }.Order(StringComparer.Ordinal),
        output.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
    Assert.Equal(ToolOutputText, output.GetProperty("text").GetString());
    Assert.False(output.GetProperty("isError").GetBoolean());
    JsonElement image = Assert.Single(output.GetProperty("images").EnumerateArray());
    Assert.Equal(new[] { "hash", "mediaType", "byteLength" }.Order(StringComparer.Ordinal),
        image.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
    Assert.Equal(Convert.ToHexString(SHA256.HashData(imageBytes)).ToLowerInvariant(), image.GetProperty("hash").GetString());
    Assert.Equal("image/png", image.GetProperty("mediaType").GetString());
    Assert.Equal(imageBytes.Length, image.GetProperty("byteLength").GetInt32());
    Assert.Equal(ToolDetailsMarker, output.GetProperty("details").GetProperty("privateMarker").GetString());
  }

  private static void AssertRestoredOutput(ToolOutput? output, byte[] imageBytes) {
    ToolOutput restored = Assert.IsType<ToolOutput>(output);
    Assert.Equal(ToolOutputText, restored.Text);
    Assert.False(restored.IsError);
    Assert.NotNull(restored.Details);
    Assert.Equal(ToolDetailsMarker, restored.Details.Value.GetProperty("privateMarker").GetString());
    DataContent image = Assert.Single(restored.Images);
    Assert.Equal("image/png", image.MediaType);
    Assert.Equal(imageBytes, image.Data.ToArray());
  }

  private static void AssertImageBytes(JsonElement image, byte[] expected) {
    JsonElement imageUrl = image.GetProperty("image_url");
    string dataUrl = imageUrl.ValueKind == JsonValueKind.String
        ? imageUrl.GetString()! : imageUrl.GetProperty("url").GetString()!;
    const string prefix = "data:image/png;base64,";
    Assert.StartsWith(prefix, dataUrl);
    Assert.Equal(expected, Convert.FromBase64String(dataUrl[prefix.Length..]));
  }

  private static byte[] TinyPng() {
    using var bitmap = new SKBitmap(1, 1);
    bitmap.SetPixel(0, 0, SKColors.Blue);
    using var image = SKImage.FromBitmap(bitmap);
    using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
    return encoded.ToArray();
  }

  private static bool HasType(JsonElement item, string type) =>
      item.TryGetProperty("type", out JsonElement value) && value.GetString() == type;

  private static void AssertCall(JsonElement function, bool background) {
    Assert.Equal("lookup", function.GetProperty("name").GetString());
    using JsonDocument arguments = JsonDocument.Parse(function.GetProperty("arguments").GetString()!);
    Assert.Equal("abc", arguments.RootElement.GetProperty("key").GetString());
    Assert.Equal(background, arguments.RootElement.TryGetProperty("background", out JsonElement option));
    if (background)
      Assert.True(option.GetBoolean());
  }

  private static string WireText(JsonElement content) => content.ValueKind == JsonValueKind.String
      ? content.GetString()! : string.Concat(content.EnumerateArray().Select(part => part.GetProperty("text").GetString()));

  private static async Task AssertPublicTextAsync(PrimarySession session, params string[] expected) {
    SessionSnapshot snapshot = await session.ReadSnapshotAsync();
    Assert.False(snapshot.AdmissionFenced);
    Assert.Null(snapshot.UnsettledExecutionId);
    TranscriptHistoryPage history = await session.Transcript.ReadHistoryAsync(
        new(TranscriptHistoryMode.Latest, snapshot.HistoryRevision));
    List<string> textRuns = [];
    foreach (TranscriptEntryDescriptor entry in history.Entries.Where(entry => entry.Entry.Kind == TranscriptEntryKind.Text)) {
      MessageContentPage page = await session.Transcript.ReadContentAsync(entry.Text!.From);
      var text = new System.Text.StringBuilder(page.Text);
      while (page.HasMore) {
        page = await session.Transcript.ReadContentAsync(page.Next);
        text.Append(page.Text);
      }
      textRuns.Add(text.ToString());
    }

    Assert.Equal(expected, textRuns);
    Assert.All(textRuns, text => {
      Assert.DoesNotContain("thought", text);
      Assert.DoesNotContain("private-reasoning", text);
    });
  }

  private static Dictionary<Guid, LlmProviderResponse> AssertCompletedContexts(
      TemporaryDatabase database, int count, Guid connectionId, LlmApi api) {
    List<StoredRequest> requests = StoredExecutions.ReadRequests(database);
    Dictionary<Guid, LlmProviderResponse> contexts = ReadProviderResponses(database);
    Assert.Equal(count, requests.Count);
    Assert.Equal(count, contexts.Count);
    Assert.All(requests, request => {
      Assert.Equal(ExecutionOutcome.Completed, request.Outcome);
      Assert.True(contexts.ContainsKey(request.RequestId));
      LlmProviderScope scope = contexts[request.RequestId].Scope;
      Assert.Equal(connectionId, scope.ConnectionId);
      Assert.Equal(api, scope.Api);
      Assert.Equal("fixture-model", scope.ModelId);
    });
    return contexts;
  }

  private static Dictionary<Guid, LlmProviderResponse> ReadProviderResponses(TemporaryDatabase database) {
    using SqliteConnection connection = database.OpenReadOnlyConnection();
    using SqliteCommand command = connection.CreateCommand();
    command.CommandText = "SELECT request_id, response_json FROM execution_provider_context;";
    using SqliteDataReader reader = command.ExecuteReader();
    var responses = new Dictionary<Guid, LlmProviderResponse>();
    while (reader.Read())
      responses.Add(Guid.Parse(reader.GetString(0)), JsonSerializer.Deserialize<LlmProviderResponse>(reader.GetString(1))!);
    return responses;
  }

  // Preserve native values but vary property ordering in the server's completed output.
  private static string ReorderCompletedOutput(string stream) {
    return string.Join("\n\n", stream.Split("\n\n", StringSplitOptions.RemoveEmptyEntries).Select(@event => {
      string[] lines = @event.Split('\n');
      if (lines[0] != "event: response.completed")
        return @event;
      JsonObject completed = JsonNode.Parse(lines[1][6..])!.AsObject();
      JsonArray output = completed["response"]!["output"]!.AsArray();
      for (int i = 0; i < output.Count; i++) {
        JsonObject item = output[i]!.AsObject();
        var reordered = new JsonObject();
        foreach (var property in item.Reverse())
          reordered.Add(property.Key, property.Value?.DeepClone());
        output[i] = reordered;
      }
      return lines[0] + "\ndata: " + completed.ToJsonString();
    })) + "\n\n";
  }

  private sealed class LoopSocket : WebSocket {
    private readonly Queue<byte[]> frames;
    private readonly bool closeWhenExhausted;
    private int offset;
    internal List<JsonObject> Requests { get; } = [];
    internal bool Disposed { get; private set; }
    internal Func<CancellationToken, Task>? AfterCreated { get; init; }
    internal bool FailSend { get; init; }
    private int reads;

    internal LoopSocket(string[] streams, bool closeWhenExhausted = false) {
      this.closeWhenExhausted = closeWhenExhausted;
      frames = new(streams.SelectMany(stream => stream.Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
          .Select(@event => @event.Split('\n').Single(line => line.StartsWith("data: ", StringComparison.Ordinal))[6..])
          .Select(json => Encoding.UTF8.GetBytes(json)));
    }

    internal WebSocketCloseStatus PeerClose { get; init; } = (WebSocketCloseStatus)1012;
    public override WebSocketCloseStatus? CloseStatus => closeWhenExhausted ? PeerClose : null;
    public override string? CloseStatusDescription => null;
    public override WebSocketState State => Disposed ? WebSocketState.Closed : WebSocketState.Open;
    public override string? SubProtocol => null;
    public override void Abort() => Dispose();
    public override void Dispose() => Disposed = true;
    public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => throw new NotSupportedException();
    public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => throw new NotSupportedException();
    public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) {
      cancellationToken.ThrowIfCancellationRequested();
      Assert.Equal(WebSocketMessageType.Text, messageType);
      Assert.True(endOfMessage);
      Requests.Add(JsonNode.Parse(buffer.AsSpan())!.AsObject());
      return FailSend ? Task.FromException(new WebSocketException()) : Task.CompletedTask;
    }
    public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) {
      cancellationToken.ThrowIfCancellationRequested();
      if (reads++ == 1 && AfterCreated is not null)
        await AfterCreated(cancellationToken);
      if (frames.Count == 0) {
        if (closeWhenExhausted)
          return new(0, WebSocketMessageType.Close, true);
        throw new WebSocketException("Synthetic interrupted response");
      }
      byte[] frame = frames.Peek();
      int count = Math.Min(buffer.Count, frame.Length - offset);
      frame.AsSpan(offset, count).CopyTo(buffer.AsSpan());
      offset += count;
      bool end = offset == frame.Length;
      if (end) { frames.Dequeue(); offset = 0; }
      return new(count, WebSocketMessageType.Text, end);
    }
  }

  // Own the routing invokers, but borrow handlers; the test's using declarations own those handlers.
  private sealed class ChatGptLoopTransport(FakeOpenAIIdentity identity, params ScriptedOpenAIHandler[] responses) : HttpMessageHandler {
    private readonly HttpMessageInvoker auth = new(identity, false);
    private readonly HttpMessageInvoker[] handlers = [.. responses.Select(handler => new HttpMessageInvoker(handler, false))];
    internal List<ScriptedOpenAIRequest> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
      Uri uri = request.RequestUri!;
      if (uri.GetLeftPart(UriPartial.Authority) == FakeOpenAIIdentity.Issuer.GetLeftPart(UriPartial.Authority))
        return await auth.SendAsync(request, cancellationToken);
      Assert.Equal("https://api.openai.com", uri.GetLeftPart(UriPartial.Authority));
      Assert.Equal("/v1/responses", uri.AbsolutePath);
      string body = await request.Content!.ReadAsStringAsync(cancellationToken);
      Requests.Add(new(request.Method, uri, request.Headers.Authorization?.ToString(), body));
      return await handlers[Math.Min(Requests.Count, handlers.Length) - 1].SendAsync(request, cancellationToken);
    }

    protected override void Dispose(bool disposing) {
      if (disposing) {
        auth.Dispose();
        foreach (var handler in handlers)
          handler.Dispose();
      }
      base.Dispose(disposing);
    }
  }

  // Own the real bridge and execution together so even assertion failures join work before SQLite closes.
  private sealed class ManagedSession : IAsyncDisposable {
    private readonly UrdStore store;
    private readonly ProviderManager manager;
    private readonly string workingDirectory;
    private PrimarySession? session;
    private LlmApi? modelApi;

    internal ManagedSession(TemporaryDatabase database, HttpMessageHandler handler) {
      store = TestProfileSecrets.Open(database.Path);
      workingDirectory = Path.GetDirectoryName(database.Path)!;
      manager = new(store, () => new Uri("http://127.0.0.1:1234/auth/callback"), handler, copilotClientId: "fixture-client");
    }

    internal PrimarySession Session => session!;
    internal ProviderConnection Connection { get; private set; } = null!;

    internal Task OpenAsync(LlmApi api, IReadOnlyList<AIFunction> tools) =>
        OpenAsync(api, TestAgentTool.CreateToolCatalog(tools));

    internal async Task OpenAsync(LlmApi api, ToolCatalog tools,
        Guid? sessionId = null, Guid? connectionId = null, bool copilot = false) {
      if (connectionId is { } savedConnection) {
        Connection = await manager.GetAsync(savedConnection);
      } else if (copilot) {
        Connection = await manager.AddGitHubCopilotAsync("managed execution");
        ProviderState state = store.Providers.SetCredentials(Connection.Id, 0, new("fixture-client", "42", "octocat"),
            new(null, "fixture-copilot-token", "fixture-github-token", null, DateTimeOffset.UtcNow.AddHours(1), []));
        Assert.True(store.Providers.SaveCatalog(Connection.Id, state.Generation,
            new(Connection.Id, DateTimeOffset.UtcNow, [new("fixture-model", "Fixture", Api: api)])));
      } else {
        Connection = await manager.AddCustomAsync(new("managed execution", api, new Uri("https://fixture.invalid/v1/"), AuthenticationMethod.None));
      }
      modelApi = Connection.Route == ProviderRoute.GitHubCopilot ? api : null;
      SessionRecord record = sessionId is { } savedSession
          ? Assert.IsType<SessionRecord>(store.Sessions.Read(savedSession))
          : store.Sessions.CreatePrimary(Guid.NewGuid(), workingDirectory);
      session = new(record, store, manager.GetModel, tools);
    }

    internal IReadOnlyList<UsageRequest> ReadUsage() => store.Usage.Read(Session.Id, null, null).Recent;

    internal ToolOutput? ReadOutput(Guid requestId, string callId) =>
        store.Tools.ReadOutput(Session.Id, requestId, callId);

    internal async Task SendAsync(string text, ExecutionOutcome outcome = ExecutionOutcome.Completed) {
      var selection = new LlmSelection(Connection, "fixture-model", null, ModelFamily.Other,
          SupportsImages: false, ModelApi: modelApi);
      UserMessageReceipt receipt = await Session.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, text, selection));
      Assert.Equal(MessageAcceptance.Accepted, receipt.Acceptance);
      Guid executionId = Assert.IsType<Guid>(receipt.ExecutionId);
      Assert.Equal(outcome, (await Session.WaitForExecutionFinishAsync(executionId).WaitAsync(TestTimeout)).Outcome);
    }

    public async ValueTask DisposeAsync() {
      if (session is not null) {
        await session.StopAcceptingUserMessagesAsync();
        await session.StopExecutionAsync().WaitAsync(TestTimeout);
      }
      await manager.ShutdownAsync().WaitAsync(TestTimeout);
      manager.Dispose();
      store.Dispose();
    }
  }
}

#pragma warning restore MEAI001
