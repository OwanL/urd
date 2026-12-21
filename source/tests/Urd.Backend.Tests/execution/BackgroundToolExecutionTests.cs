using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Urd.Backend.Tests.Support;
using Urd.Core.Compaction;
using Urd.Core.Execution;
using Urd.Core.Providers;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.Tools;
using Xunit;
using static Urd.Backend.Tests.Support.ScriptedResponses;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Execution;

public sealed class BackgroundToolExecutionTests {
  [Fact]
  public async Task ResultReadyDuringPreparationSkipsStaleSend() {
    var client = new ScriptedChatClient(Complete);
    var response = await LlmResponseRunner.RunAsync(new(TestLlmSelection.Default, client),
        [new(ChatRole.User, "start")], new ChatOptions(), Guid.NewGuid(),
        _ => Task.CompletedTask, (_, _) => Task.CompletedTask, () => Task.CompletedTask,
        CancellationToken.None, activity: new("Preparing"), backgroundReady: Task.CompletedTask);
    Assert.IsType<LlmResponseRunner.BackgroundResultReadyException>(response.Failure);
    Assert.Equal(0, client.Calls);
    Assert.False(response.OutputObserved);
  }

  [Fact]
  public async Task ResultReadyAfterVisibleTextLeavesResponseIntact() {
    var entered = Signal();
    var release = Signal();
    var ready = Signal();
    var client = new ScriptedChatClient(token => Paused(entered, release, token));
    List<string> output = [];
    var read = LlmResponseRunner.RunAsync(new(TestLlmSelection.Default, client),
        [new(ChatRole.User, "start")], new ChatOptions(), Guid.NewGuid(),
        chunk => { output.Add(chunk.Text); return Task.CompletedTask; },
        (_, _) => Task.CompletedTask, () => Task.CompletedTask,
        CancellationToken.None, activity: new("Preparing"), backgroundReady: ready.Task);
    await entered.Task.WaitAsync(TestTimeout);
    ready.SetResult();
    release.SetResult();
    var response = await read.WaitAsync(TestTimeout);
    Assert.Null(response.Failure);
    Assert.True(response.OutputObserved);
    Assert.Equal("visible", string.Concat(output));
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task SilentChatGptRequestClosesBeforeDeliveringLateResultExactlyOnce(bool afterOutputLimit) {
    var entered = Signal();
    var closed = Signal();
    int calls = 0;
    var tool = new TestAgentTool("work", async (_, _, cancellation) => {
      await entered.Task.WaitAsync(cancellation);
      return new ToolOutput("late result", []);
    });
    var client = new ScriptedChatClient(token => Interlocked.Increment(ref calls) switch {
      1 => ToolBatch(token, Background("late")),
      2 when afterOutputLimit => Oversized(),
      2 or 3 when !closed.Task.IsCompleted => Silent(token),
      3 or 4 when closed.Task.IsCompleted => Complete(token),
      _ => throw new InvalidOperationException("Unexpected or concurrent replacement.")
    });
    using var database = new TemporaryDatabase();
    using var store = TestStore.Open(database);
    using var wrapped = new PrepassTolerantChatClient(client);
    List<OutputRecovery> observations = [];
    await using var manager = new SessionManager(store, _ => wrapped, [tool], Path.GetDirectoryName(database.Path)!) {
      ReportOutputRecovery = observations.Add
    };
    var session = await manager.CreatePrimaryAsync();
    var selection = TestLlmSelection.Create(TestLlmSelection.Default.Connection with { Route = ProviderRoute.ChatGpt });
    var receipt = await session.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, "start", selection));
    var result = await session.WaitForExecutionFinishAsync(receipt.ExecutionId!.Value).WaitAsync(TimeSpan.FromSeconds(50));
    Assert.Equal(ExecutionOutcome.Completed, result.Outcome);
    Assert.Equal(afterOutputLimit ? 4 : 3, calls);
    if (afterOutputLimit) {
      Assert.Null(client.Options[2]!.Tools);
      Assert.Collection(observations, decision => Assert.Equal(Retraction.Retracted, decision.Retraction),
          outcome => Assert.Equal(Replacement.RefreshRequested, outcome.Replacement));
    } else {
      Assert.Empty(observations);
    }
    Assert.Single(StoredTools.Read(database));
    Assert.Single(client.LastRequest, message => message.Text.Contains("late result", StringComparison.Ordinal));
    Assert.Single((await session.Transcript.ReadHistoryAsync(new(TranscriptHistoryMode.Latest, 0))).Entries,
        entry => entry.Entry.Kind == TranscriptEntryKind.ToolCompletion);

    async IAsyncEnumerable<ChatResponseUpdate> Silent([EnumeratorCancellation] CancellationToken token) {
      entered.TrySetResult();
      try {
        await Task.Delay(Timeout.Infinite, token);
      } finally {
        closed.TrySetResult();
      }
      yield break;
    }
  }

  [Fact]
  public async Task SilentReplacementAlsoReceivesLaterBackgroundResultsExactlyOnce() {
    var first = Signal();
    var second = Signal();
    int closed = 0;
    int calls = 0;
    var tool = new TestAgentTool("work", async (_, context, cancellation) => {
      await (context.CallId == "first" ? first : second).Task.WaitAsync(cancellation);
      return new ToolOutput($"result from {context.CallId}", []);
    });
    var client = new ScriptedChatClient(token => Interlocked.Increment(ref calls) switch {
      1 => ToolBatch(token, Background("first"), Background("second")),
      2 => Silent(first, token),
      3 when closed == 1 => Silent(second, token),
      4 when closed == 2 => Complete(token),
      _ => throw new InvalidOperationException("Unexpected or concurrent replacement.")
    });
    await using var fixture = new ExecutionFixture(client, tools: [tool]);
    var selection = TestLlmSelection.Create(TestLlmSelection.Default.Connection with { Route = ProviderRoute.ChatGpt });
    var receipt = await fixture.Session.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, "start", selection));
    var result = await fixture.Session.WaitForExecutionFinishAsync(receipt.ExecutionId!.Value)
        .WaitAsync(TimeSpan.FromSeconds(80));
    Assert.Equal(ExecutionOutcome.Completed, result.Outcome);
    Assert.Equal(4, calls);
    Assert.Equal(["first", "second"], StoredTools.Read(fixture.Database).Select(tool => tool.CallId));
    foreach (string id in new[] { "first", "second" })
      Assert.Single(client.LastRequest, message => message.Text.Contains($"result from {id}", StringComparison.Ordinal));
    var transcript = await fixture.Session.Transcript.ReadHistoryAsync(new(TranscriptHistoryMode.Latest, 0));
    Assert.Equal(2, transcript.Entries.Count(entry => entry.Entry.Kind == TranscriptEntryKind.ToolCompletion));

    async IAsyncEnumerable<ChatResponseUpdate> Silent(TaskCompletionSource entered,
        [EnumeratorCancellation] CancellationToken token) {
      entered.TrySetResult();
      try {
        await Task.Delay(Timeout.Infinite, token);
      } finally {
        Interlocked.Increment(ref closed);
      }
      yield break;
    }
  }

  [Fact]
  public async Task InvalidBackgroundReportsOnceAfterForcedClaimEvenIfObserverFails() {
    using var database = new TemporaryDatabase();
    using var store = TestStore.Open(database);
    int requests = 0;
    var client = new ScriptedChatClient(token => ++requests == 1
        ? ToolBatch(token, new FunctionCallContent("ask", "ask_agent", new Dictionary<string, object?> {
          ["recipient"] = "other", ["prompt"] = "why?", ["wake"] = false, ["background"] = "private"
        }))
        : Complete(token));
    using var wrapped = new PrepassTolerantChatClient(client);
    List<(Guid, ToolArgumentRejection)> reports = [];
    await using var manager = new SessionManager(store, _ => wrapped, [], Path.GetDirectoryName(database.Path)!) {
      ReportToolRejection = (id, reason) => {
        reports.Add((id, reason));
        throw new InvalidOperationException("broken observer");
      }
    };
    var session = await manager.CreatePrimaryAsync();
    var receipt = await session.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, "start", TestLlmSelection.Default));
    var result = await session.WaitForExecutionFinishAsync(Assert.IsType<Guid>(receipt.ExecutionId)).WaitAsync(TestTimeout);
    Assert.Equal(ExecutionOutcome.Completed, result.Outcome);
    var tool = Assert.Single(StoredTools.Read(database));
    Assert.True(tool.Background);
    Assert.Equal(ExecutionOutcome.Failed, tool.Outcome);
    Assert.Contains("The background option must be a boolean.", tool.ResultJson, StringComparison.Ordinal);
    Assert.Equal((tool.RequestId, ToolArgumentRejection.BackgroundOptionNotBoolean), Assert.Single(reports));
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  [InlineData("true")]
  public async Task CoordinationToolsValidateBackgroundButAlwaysReturnDirectly(object background) {
    using var database = new TemporaryDatabase();
    using var store = TestStore.Open(database);
    var arguments = new Dictionary<string, object?> { ["background"] = background };
    int requests = 0;
    var client = new ScriptedChatClient(token => Interlocked.Increment(ref requests) == 1
        ? ToolBatch(token, new FunctionCallContent("check", "list_pending_calls", arguments),
            new FunctionCallContent("cancel", "cancel_pending_calls", arguments),
            new FunctionCallContent("list", "list_agents", arguments),
            new FunctionCallContent("reply", "answer_agent", new Dictionary<string, object?>(arguments) { ["answer"] = "yes" }))
        : Complete(token));
    using var wrapped = new PrepassTolerantChatClient(client);
    await using var manager = new SessionManager(store, _ => wrapped);
    var session = await manager.CreatePrimaryAsync();
    var receipt = await session.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, "start", TestLlmSelection.Default));
    var result = await session.WaitForExecutionFinishAsync(receipt.ExecutionId!.Value).WaitAsync(TestTimeout);

    Assert.Equal(ExecutionOutcome.Completed, result.Outcome);
    var calls = StoredTools.Read(database);
    Assert.Equal(["check", "cancel", "list", "reply"], calls.Select(call => call.CallId));
    var replies = client.LastRequest.SelectMany(message => message.Contents).OfType<FunctionResultContent>()
        .ToDictionary(reply => reply.CallId, reply => Assert.IsType<string>(reply.Result));
    Assert.All(calls, call => {
      Assert.True(call.Started);
      Assert.False(call.Background);
      bool success = background is bool && call.Name != "answer_agent";
      Assert.Equal(success ? ExecutionOutcome.Completed : ExecutionOutcome.Failed, call.Outcome);
      using JsonDocument saved = JsonDocument.Parse(call.ArgumentsJson);
      Assert.Equal(JsonSerializer.Serialize(background), saved.RootElement.GetProperty("background").GetRawText());
      var offered = Assert.Single(client.Options[0]!.Tools!.OfType<AIFunctionDeclaration>(), tool => tool.Name == call.Name);
      var option = offered.JsonSchema.GetProperty("properties").GetProperty("background");
      Assert.Equal("boolean", option.GetProperty("type").GetString());
      Assert.Contains("Ignored", option.GetProperty("description").GetString(), StringComparison.Ordinal);
      if (background is not bool)
        Assert.Contains("The background option must be a boolean.", replies[call.CallId], StringComparison.Ordinal);
    });
    if (background is bool) {
      Assert.Equal("[]", replies["check"]);
      Assert.Contains("Cancellation requested for 0", replies["cancel"], StringComparison.Ordinal);
      Assert.Contains("(you)", replies["list"], StringComparison.Ordinal);
      Assert.Contains("There is no current question to answer.", replies["reply"], StringComparison.Ordinal);
    }
  }

  [Theory]
  [InlineData(ModelFamily.OpenAI, "write", "edit", "read")]
  [InlineData(ModelFamily.Anthropic, "Write", "Edit", "Read")]
  [InlineData(ModelFamily.Google, "write_file", "replace", "read_file")]
  public async Task FileToolsIgnoreBackgroundAndReturnOrderedResults(ModelFamily family, string write, string edit, string read) {
    var files = new FileMutationQueue();
    string path = family == ModelFamily.OpenAI ? "path" : "file_path";
    var arguments = new Dictionary<string, object?> { [path] = "note.txt", ["background"] = true };
    var change = new Dictionary<string, object?>(arguments);
    if (family == ModelFamily.OpenAI) {
      change["edits"] = new[] { new { oldText = "before", newText = "after" } };
    } else {
      change["old_string"] = "before";
      change["new_string"] = "after";
      if (family == ModelFamily.Google)
        change["instruction"] = "Update the note.";
    }
    int requests = 0;
    var client = new ScriptedChatClient(token => Interlocked.Increment(ref requests) == 1
        ? ToolBatch(token,
            new("save", write, new Dictionary<string, object?>(arguments) { ["content"] = "before" }),
            new("change", edit, change), new("check", read, arguments),
            new("invalid", write, new Dictionary<string, object?> {
              [path] = "rejected.txt", ["content"] = "invalid", ["background"] = "true"
            }))
        : Complete(token));
    await using var fixture = new ExecutionFixture(client, tools: [new WriteTool(files), new EditTool(files), new ReadTool(files)]);
    var selection = TestLlmSelection.Default with { Family = family };
    var receipt = await fixture.Session.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, "go", selection));
    var result = await fixture.Session.WaitForExecutionFinishAsync(receipt.ExecutionId!.Value).WaitAsync(TestTimeout);

    Assert.Equal(ExecutionOutcome.Completed, result.Outcome);
    Assert.All(StoredTools.Read(fixture.Database), call => {
      Assert.False(call.Background);
      Assert.Equal(call.CallId == "invalid" ? ExecutionOutcome.Failed : ExecutionOutcome.Completed, call.Outcome);
    });
    var replies = client.LastRequest.SelectMany(message => message.Contents).OfType<FunctionResultContent>().ToArray();
    Assert.Equal(["save", "change", "check", "invalid"], replies.Select(reply => reply.CallId));
    Assert.Equal("after", replies[2].Result);
    Assert.Contains("The background option must be a boolean.", Assert.IsType<string>(replies[3].Result), StringComparison.Ordinal);
    Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(fixture.Database.Path)!, "rejected.txt")));
  }

  [Fact]
  public async Task WaitingSteeringAndCompletionShareOneDriverAndRespectRequestBoundaries() {
    var releaseTool = Signal();
    var waiting = Signal();
    var saved = Signal();
    var providerEntered = Signal();
    var releaseProvider = Signal();
    var tool = new TestAgentTool("work", async (arguments, context, cancellation) => {
      Assert.Equal("background", context.CallId);
      Assert.False(arguments.TryGetProperty("background", out _));
      await releaseTool.Task.WaitAsync(cancellation);
      return new ToolOutput("background result", []);
    });
    int requests = 0;
    var client = new ScriptedChatClient(token => Interlocked.Increment(ref requests) switch {
      1 => ToolBatch(token, Background("background")),
      3 => Paused(providerEntered, releaseProvider, token),
      _ => Complete(token)
    });
    await using var fixture = new ExecutionFixture(client, tools: [tool]);
    using IDisposable subscription = await fixture.Session.SubscribeAsync(change => {
      if (change.Status == "waiting")
        waiting.TrySetResult();
      if (StoredTools.Read(fixture.Database).Any(call => call.ResultJson is not null))
        saved.TrySetResult();
    }, watched: true);
    Guid execution = await fixture.StartExecutionAsync("start");
    try {
      await waiting.Task.WaitAsync(TestTimeout);
      Assert.Equal(2, client.Calls);
      SessionSnapshot snapshot = await fixture.Session.ReadSnapshotAsync();
      Assert.Equal(execution, snapshot.UnsettledExecutionId);
      Assert.False(snapshot.AdmissionFenced);
      Assert.False(snapshot.StopRequested);
      Assert.True(snapshot.IsWaitingForBackgroundTools);
      var activity = Assert.IsType<BackgroundToolActivity>(snapshot.BackgroundTools);
      Assert.Equal("work", Assert.Single(activity.Names));
      Assert.Equal(0, activity.AdditionalCount);
      SessionWorkingTime parked = Assert.IsType<SessionWorkingTime>(snapshot.WorkingTime);
      Assert.Equal(new SessionWorkingTimeActive(SessionWorkingTimeCategory.BackgroundWait, "other", null, parked.StartedAt!.Value),
          parked.Breakdown?.Active);
      UserMessageReceipt steering = await fixture.Session.SubmitUserMessageAsync(
          new(Guid.NewGuid(), 0, "steer", TestLlmSelection.Default));
      Assert.Equal(execution, steering.ExecutionId);
      await providerEntered.Task.WaitAsync(TestTimeout);
      SessionSnapshot running = await fixture.Session.ReadSnapshotAsync();
      Assert.False(running.IsWaitingForBackgroundTools);
      Assert.Null(running.BackgroundTools);
      Assert.Equal("generation", running.WorkingTime?.Breakdown?.Active?.Kind);
      Assert.Single(client.LastRequest, message => message.Role == ChatRole.User && message.Text == "steer");
      IEnumerable<ChatMessage> inFlight = client.LastRequestSource;
      string[] frozen = inFlight.Select(message => message.Text).ToArray();
      releaseTool.TrySetResult();
      await saved.Task.WaitAsync(TestTimeout);
      Assert.Equal(3, client.Calls);
      Assert.Equal(frozen, inFlight.Select(message => message.Text));
      Assert.DoesNotContain((await fixture.Session.Transcript.ReadHistoryAsync(new(TranscriptHistoryMode.Latest, 0))).Entries,
          entry => entry.Entry.Kind == TranscriptEntryKind.ToolCompletion);
      releaseProvider.TrySetResult();
      Assert.Equal(ExecutionOutcome.Completed,
          (await fixture.Session.WaitForExecutionFinishAsync(execution).WaitAsync(TestTimeout)).Outcome);
      SessionSnapshot settled = await fixture.Session.ReadSnapshotAsync();
      Assert.False(settled.IsWaitingForBackgroundTools);
      Assert.Null(settled.BackgroundTools);
      SessionWorkingTime measured = Assert.IsType<SessionWorkingTime>(settled.WorkingTime);
      Assert.Null(measured.StartedAt);
      Assert.Equal(measured.CompletedMilliseconds, measured.Breakdown!.Completed.Sum(bucket => bucket.Milliseconds));
      Assert.Equal(4, client.Calls);
      Assert.Equal(frozen, inFlight.Select(message => message.Text));
      string placeholder = Assert.IsType<string>(Assert.Single(client.Requests[1].SelectMany(message => message.Contents)
          .OfType<FunctionResultContent>()).Result);
      Assert.StartsWith("Background tool started:", placeholder);
      Assert.Contains("one short sentence naming what you're waiting for", placeholder, StringComparison.Ordinal);
      Assert.Equal(placeholder, Assert.IsType<string>(Assert.Single(client.LastRequest.SelectMany(message => message.Contents)
          .OfType<FunctionResultContent>()).Result));
      ChatMessage completion = Assert.Single(client.LastRequest,
          message => message.Text.StartsWith("Results from background work call, ID: background\n", StringComparison.Ordinal));
      Assert.Equal(ChatRole.User, completion.Role);
      Assert.Equal("Results from background work call, ID: background\n",
          completion.Contents.OfType<TextContent>().First().Text);
      Assert.Contains("background result", completion.Text, StringComparison.Ordinal);
      Assert.Single((await fixture.Session.Transcript.ReadHistoryAsync(new(TranscriptHistoryMode.Latest, 0))).Entries,
          entry => entry.Entry.Kind == TranscriptEntryKind.ToolCompletion);
      Assert.All(client.Options, options => {
        var declaration = Assert.IsAssignableFrom<AIFunctionDeclaration>(Assert.Single(options!.Tools!));
        Assert.Equal("boolean", declaration.JsonSchema.GetProperty("properties").GetProperty("background").GetProperty("type").GetString());
        Assert.False(declaration.JsonSchema.TryGetProperty("required", out JsonElement required)
            && required.EnumerateArray().Any(value => value.GetString() == "background"));
      });
    } finally {
      releaseTool.TrySetResult();
      releaseProvider.TrySetResult();
    }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task StopOrTerminalProviderFailureWaitsForToolCleanupBeforeSettlement(bool providerFails) {
    var cleanupEntered = Signal();
    var cleanupRelease = Signal();
    var providerEntered = Signal();
    var providerRelease = Signal();
    var never = Signal();
    var tool = new TestAgentTool("work", async (_, _, cancellation) => {
      try {
        await never.Task.WaitAsync(cancellation);
      } finally {
        cleanupEntered.TrySetResult();
        await cleanupRelease.Task;
      }
      return new ToolOutput("finished", []);
    });
    int requests = 0;
    var client = new ScriptedChatClient(token => Interlocked.Increment(ref requests) switch {
      1 => ToolBatch(token, Background("background")),
      2 => Later(token),
      _ => Complete(token)
    });
    await using var fixture = new ExecutionFixture(client, tools: [tool]);
    Guid execution = await fixture.StartExecutionAsync("start");
    Task<SessionExecutionResult> settlement = fixture.Session.WaitForExecutionFinishAsync(execution);
    try {
      await providerEntered.Task.WaitAsync(TestTimeout);
      if (!providerFails)
        Assert.Equal(StopStatus.Requested, (await fixture.Session.RequestStopAsync(execution)).Status);
      await cleanupEntered.Task.WaitAsync(TestTimeout);
      Assert.False(settlement.IsCompleted);
      Assert.Equal(execution, (await fixture.Session.ReadSnapshotAsync()).UnsettledExecutionId);
      UserMessageReceipt late = await fixture.Session.SubmitUserMessageAsync(
          new(Guid.NewGuid(), 0, "too early", TestLlmSelection.Default));
      if (!providerFails)
        Assert.Equal(MessageAcceptance.Refused, late.Acceptance);
      if (late.Acceptance == MessageAcceptance.Accepted)
        Assert.Equal(execution, late.ExecutionId);
      Assert.Single(StoredExecutions.Read(fixture.Database));
      Assert.Equal(2, client.Calls);
    } finally {
      cleanupRelease.TrySetResult();
      providerRelease.TrySetResult();
    }
    if (providerFails)
      Assert.Equal(ExecutionOutcome.Failed, (await settlement.WaitAsync(TestTimeout)).Outcome);
    else
      await EndInterruptedExecutionAsync(fixture.Session, execution, settlement);
    Assert.Equal(providerFails ? ExecutionOutcome.Cancelled : ExecutionOutcome.Failed,
        Assert.Single(StoredTools.Read(fixture.Database)).Outcome);
    Assert.NotNull(Assert.Single(StoredTools.Read(fixture.Database)).ResultJson);
    Assert.Equal(2, client.Calls);
    Guid following = await fixture.StartExecutionAsync("deliberate follow-up");
    Assert.NotEqual(execution, following);
    Assert.Equal(ExecutionOutcome.Completed,
        (await fixture.Session.WaitForExecutionFinishAsync(following).WaitAsync(TestTimeout)).Outcome);
    Assert.Equal(3, client.Calls);
    Assert.DoesNotContain(client.LastRequest, message => message.Text == "too early");

    async IAsyncEnumerable<ChatResponseUpdate> Later([EnumeratorCancellation] CancellationToken token) {
      yield return Text("later request");
      providerEntered.TrySetResult();
      if (providerFails)
        throw new IOException("terminal provider failure");
      await providerRelease.Task.WaitAsync(token);
      yield return new() { FinishReason = ChatFinishReason.Stop };
    }
  }

  [Fact]
  public async Task BackgroundSaveFaultCancelsBlockedProviderAndDrainsSiblingBeforeFencing() {
    var database = new TemporaryDatabase();
    UrdStore store = TestStore.Open(database);
    var failRelease = Signal();
    var cleanupEntered = Signal();
    var cleanupRelease = Signal();
    var providerEntered = Signal();
    var providerCancelled = Signal();
    var providerRelease = Signal();
    var never = Signal();
    var tool = new TestAgentTool("work", async (_, context, cancellation) => {
      if (context.CallId == "bad") {
        await failRelease.Task;
        return new ToolOutput("unsaved", []);
      }
      try {
        await never.Task.WaitAsync(cancellation);
      } finally {
        cleanupEntered.TrySetResult();
        await cleanupRelease.Task;
      }
      return new ToolOutput("sibling", []);
    });
    database.Execute("""
      CREATE TRIGGER reject_background_result BEFORE UPDATE OF result_json ON execution_tools
      WHEN NEW.call_id = 'bad'
      BEGIN SELECT RAISE(ABORT, 'Injected background save failure'); END;
      """);
    int requests = 0;
    var client = new ScriptedChatClient(token => Interlocked.Increment(ref requests) == 1
        ? ToolBatch(token, Background("bad"), Background("held")) : Blocked(token));
    var session = new PrimarySession(store.Sessions.CreatePrimary(Guid.NewGuid(), Path.GetDirectoryName(database.Path)),
        store, _ => client, new ToolCatalog([tool]));
    UserMessageReceipt receipt = await session.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, "go", TestLlmSelection.Default));
    Guid execution = receipt.ExecutionId!.Value;
    Task<SessionExecutionResult> settlement = session.WaitForExecutionFinishAsync(execution);
    try {
      try {
        await providerEntered.Task.WaitAsync(TestTimeout);
        failRelease.TrySetResult();
        await providerCancelled.Task.WaitAsync(TestTimeout);
        await cleanupEntered.Task.WaitAsync(TestTimeout);
        Assert.False(settlement.IsCompleted);
        Assert.True((await session.ReadSnapshotAsync()).AdmissionFenced);
      } finally {
        failRelease.TrySetResult();
        cleanupRelease.TrySetResult();
        providerRelease.TrySetResult();
        Exception failure = await Assert.ThrowsAnyAsync<Exception>(() => settlement.WaitAsync(TestTimeout));
        Assert.IsNotType<TimeoutException>(failure);
        Assert.Contains("Injected background save failure", failure.ToString(), StringComparison.Ordinal);
      }
      SessionSnapshot snapshot = await session.ReadSnapshotAsync();
      Assert.True(snapshot.AdmissionFenced);
      Assert.Equal(execution, snapshot.UnsettledExecutionId);
      Assert.Null(snapshot.LastSettlement);
      Assert.Null(Assert.Single(StoredTools.Read(database), call => call.CallId == "bad").ResultJson);
      Assert.NotNull(Assert.Single(StoredTools.Read(database), call => call.CallId == "held").ResultJson);
      Assert.Equal(2, client.Calls);
    } finally {
      if (settlement.IsCompleted) {
        store.Dispose();
        client.Dispose();
        database.Dispose();
      }
    }

    async IAsyncEnumerable<ChatResponseUpdate> Blocked([EnumeratorCancellation] CancellationToken token) {
      yield return Text("blocked provider");
      providerEntered.TrySetResult();
      try {
        await providerRelease.Task.WaitAsync(token);
      } finally {
        if (token.IsCancellationRequested)
          providerCancelled.TrySetResult();
      }
      yield return new() { FinishReason = ChatFinishReason.Stop };
    }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task ChatGptOutputLimitRefreshesSavedWorkWithoutAStaleRetryUnlessUsageWasReported(bool usage) {
    var release = Signal();
    var saved = Signal();
    var tool = new TestAgentTool("work", async (_, _, cancellation) => {
      await release.Task.WaitAsync(cancellation);
      return new ToolOutput("saved work", []);
    });
    int requests = 0;
    var client = new ScriptedChatClient(token => ++requests switch {
      1 => ToolBatch(token, Background("running")),
      2 => OversizedAfterSave(token),
      _ => Complete(token)
    });
    await using var fixture = new ExecutionFixture(client, tools: [tool]);
    using var subscription = await fixture.Session.SubscribeAsync(_ => {
      if (StoredTools.Read(fixture.Database).Any(call => call.Outcome == ExecutionOutcome.Completed))
        saved.TrySetResult();
    }, watched: true);
    var selection = TestLlmSelection.Create(TestLlmSelection.Default.Connection with { Route = ProviderRoute.ChatGpt });
    var receipt = await fixture.Session.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, "go", selection));
    await AssertExecutionOutcomeAsync(fixture.Session, Assert.IsType<Guid>(receipt.ExecutionId),
        usage ? ExecutionOutcome.Failed : ExecutionOutcome.Completed);
    Assert.Equal(usage ? 2 : 3, client.Calls);
    Assert.Single(StoredTools.Read(fixture.Database));
    if (!usage) {
      Assert.Single(client.LastRequest, message => message.Text.Contains("saved work", StringComparison.Ordinal));
      Assert.DoesNotContain(client.LastRequest, message => message.Text.Contains("discard me", StringComparison.Ordinal));
      Assert.Contains(client.Options[2]!.Tools!, tool => tool.Name == "work");
    }

    async IAsyncEnumerable<ChatResponseUpdate> OversizedAfterSave([EnumeratorCancellation] CancellationToken token) {
      yield return Text("discard me");
      release.SetResult();
      await saved.Task.WaitAsync(token);
      if (usage) yield return new() { Contents = [new UsageContent()] };
      throw new ProviderOperationException(ProviderFailure.InvalidProviderResponse) {
        OutputLimit = new("output-item-done", "reasoning", 4106, 4090,
            LlmProviderContext.MaximumOutputBytes + 100, LlmProviderContext.MaximumOutputBytes)
      };
    }
  }

  [Theory]
  [InlineData("oversized", 3)]
  [InlineData("text", 4)]
  [InlineData("tool", 5)]
  public async Task OversizedResponseDuringBackgroundWorkGetsOneReplacement(string replacement, int expectedRequests) {
    var release = Signal();
    int invocations = 0;
    var tool = new TestAgentTool("work", async (_, context, cancellation) => {
      Interlocked.Increment(ref invocations);
      if (context.CallId == "running")
        await release.Task.WaitAsync(cancellation);
      return new ToolOutput("work survived", []);
    });
    int requests = 0;
    var client = new ScriptedChatClient(token => ++requests switch {
      1 => ToolBatch(token, Background("running")),
      2 => Oversized(),
      3 when replacement == "oversized" => Oversized(),
      3 when replacement == "tool" => ToolBatch(token, new FunctionCallContent("replacement", "work", null)),
      3 => ReleaseWork(token),
      4 when replacement == "tool" => ReleaseWork(token),
      _ => Complete(token)
    });
    using var database = new TemporaryDatabase();
    using var store = TestStore.Open(database);
    using var wrapped = new PrepassTolerantChatClient(client);
    List<OutputRecovery> observations = [];
    await using var manager = new SessionManager(store, _ => wrapped, [tool], Path.GetDirectoryName(database.Path)!) {
      ReportOutputRecovery = entry => {
        observations.Add(entry);
        if (replacement == "tool")
          throw new InvalidOperationException("broken observer");
      }
    };
    var session = await manager.CreatePrimaryAsync();
    var receipt = await session.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, "start", TestLlmSelection.Default));
    var result = await session.WaitForExecutionFinishAsync(Assert.IsType<Guid>(receipt.ExecutionId)).WaitAsync(TestTimeout);
    Assert.Equal(2, observations.Count);
    var decision = observations[0];
    var outcome = observations[1];
    Assert.Equal(Retraction.Retracted, decision.Retraction);
    Assert.NotNull(decision.RecoveryId);
    Assert.Equal(decision.RecoveryId, outcome.RecoveryId);
    Assert.Equal(decision.RequestId, outcome.RequestId);
    if (replacement == "oversized") {
      Assert.Equal(Replacement.Failed, outcome.Replacement);
      Assert.NotNull(outcome.RepeatedRecoveryId);
      Assert.NotEqual(decision.RecoveryId, outcome.RepeatedRecoveryId);
      Assert.Null(outcome.Save);
    } else {
      Assert.Equal(Replacement.Completed, outcome.Replacement);
      Assert.Equal(ResponseSave.Accepted, outcome.Save);
    }
    Assert.Equal(replacement == "oversized" ? ExecutionOutcome.Failed : ExecutionOutcome.Completed, result.Outcome);
    Assert.Equal(expectedRequests, client.Calls);
    var offered = client.Options[1]!.Tools!;
    Assert.Single(offered, tool => tool.Name == "work");
    Assert.Equal(client.Options[0]!.Tools!.Select(tool => tool.Name), offered.Select(tool => tool.Name));
    Assert.Null(client.Options[2]!.Tools);
    Assert.Equal(1, invocations);
    var tools = StoredTools.Read(database);
    Assert.Equal(replacement == "tool" ? 2 : 1, tools.Count);
    if (replacement == "tool") {
      var rejected = Assert.Single(tools, call => call.CallId == "replacement");
      Assert.Equal(ExecutionOutcome.Failed, rejected.Outcome);
      Assert.Contains("not offered", rejected.ResultJson, StringComparison.Ordinal);
      var feedback = Assert.Single(client.Requests[3].SelectMany(message => message.Contents)
          .OfType<FunctionResultContent>(), result => result.CallId == "replacement");
      Assert.Contains("not offered", Assert.IsType<string>(feedback.Result), StringComparison.Ordinal);
    }
    if (replacement != "oversized") {
      Assert.Contains(client.LastRequest, message => message.Text.Contains("work survived", StringComparison.Ordinal));
      Assert.DoesNotContain(client.LastRequest, message => message.Text.Contains("discard me", StringComparison.Ordinal));
    }

    IAsyncEnumerable<ChatResponseUpdate> ReleaseWork(CancellationToken token) {
      release.TrySetResult();
      return Complete(token);
    }
  }

  private static async IAsyncEnumerable<ChatResponseUpdate> Oversized() {
    yield return Text("discard me");
    await Task.Yield();
    throw new ProviderOperationException(ProviderFailure.InvalidProviderResponse) {
      OutputLimit = new("output-item-done", "reasoning", 1, 4096,
          LlmProviderContext.MaximumOutputBytes + 100, LlmProviderContext.MaximumOutputBytes)
    };
  }

  private static FunctionCallContent Background(string callId) =>
      new(callId, "work", new Dictionary<string, object?> { ["background"] = true });
}
