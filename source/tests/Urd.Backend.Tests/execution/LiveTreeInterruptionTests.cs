using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.Preferences;
using Urd.Core.Providers;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.Tools;
using Xunit;
using static Urd.Backend.Tests.Support.ScriptedResponses;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Execution;

public sealed class LiveTreeInterruptionTests {
  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task StoppingOneDelegationRecordsCancellationAfterDrainingItsDescendants(bool throughActivity) {
    var descendantEntered = Signal();
    var descendantJoining = Signal();
    var descendantRelease = Signal();
    var siblingEntered = Signal();
    var siblingRelease = Signal();
    var holdDescendant = Signal();
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    using var providers = await CreateProvidersAsync(store);
    ProviderConnection connection = Assert.Single(await providers.ListAsync());
    using var client = new ScriptedChatClient((request, token) => PrepassOr(request, () =>
        request.Messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>().Any()
            ? Complete(token) : request.LastUserText switch {
              "stop branch" => ToolBatch(token, Delegate("nested", "held descendant")),
              "held descendant" => Paused(descendantEntered, holdDescendant, token, descendantJoining, descendantRelease),
              "keep sibling" => Paused(siblingEntered, siblingRelease, token),
              _ => ToolBatch(token, Delegate("target", "stop branch"), Delegate("sibling", "keep sibling"))
            }, token));
    var manager = new SessionManager(store, _ => client, [], Path.GetDirectoryName(database.Path)!,
        new ModelSelector(providers));
    PrimarySession root = await manager.CreatePrimaryAsync();
    Guid run = await StartAsync(root, connection);
    try {
      await Task.WhenAll(descendantEntered.Task, siblingEntered.Task).WaitAsync(TestTimeout);
      ActivityNode tree = Assert.IsType<ActivityNode>(await manager.ReadActivityAsync(root.Id, run));
      ActivityCall target = Assert.Single(tree.Calls, call => call.CallId == "target");
      ActivityNode branch = Assert.IsType<ActivityNode>(target.Agent);
      ActivityNode descendant = Assert.IsType<ActivityNode>(Assert.Single(branch.Calls).Agent);
      ActivityNode sibling = Assert.IsType<ActivityNode>(Assert.Single(tree.Calls, call => call.CallId == "sibling").Agent);
      Assert.False(await manager.RequestCancelActivityCallAsync(root.Id, run, sibling.SessionId, sibling.ExecutionId,
          target.RequestId, target.CallId));
      Task childStop = Task.CompletedTask;
      if (throughActivity) {
        Assert.True(await manager.RequestCancelActivityCallAsync(root.Id, run, root.Id, run, target.RequestId, target.CallId));
      } else {
        var child = Assert.IsType<SubagentSession>(await manager.Registry.FindOpenAsync(branch.SessionId));
        childStop = child.StopExecutionAsync();
      }
      await descendantJoining.Task.WaitAsync(TestTimeout);
      ActivityNode draining = Assert.IsType<ActivityNode>(await manager.ReadActivityAsync(root.Id, run));
      Assert.Equal(throughActivity, Assert.Single(draining.Calls, call => call.CallId == "target").Stopping);
      Assert.Null(Assert.Single(StoredTools.Read(database), call => call.CallId == "target").ResultJson);

      descendantRelease.TrySetResult();
      await childStop.WaitAsync(TestTimeout);
      await WaitUntilAsync(async () => (await manager.ReadActivityAsync(root.Id, run)) is { } activity
          && activity.Calls.All(call => call.CallId != "target"));
      StoredTool stopped = Assert.Single(StoredTools.Read(database), call => call.CallId == "target");
      Assert.Equal(ExecutionOutcome.Cancelled, stopped.Outcome);
      Assert.Contains(throughActivity ? "The user stopped this tool call after it ran for " : "The subagent task was cancelled.",
          stopped.ResultJson!, StringComparison.Ordinal);
      Assert.False(await manager.IsSubagentLiveAsync(descendant.SessionId));
      Assert.False(await manager.IsSubagentLiveAsync(branch.SessionId));
      Assert.True(await manager.IsSubagentLiveAsync(sibling.SessionId));
      siblingRelease.TrySetResult();
      Assert.Equal(ExecutionOutcome.Completed, (await root.WaitForExecutionFinishAsync(run).WaitAsync(TestTimeout)).Outcome);
      Assert.Equal(ExecutionOutcome.Completed, Assert.Single(StoredTools.Read(database), call => call.CallId == "sibling").Outcome);
    } finally {
      holdDescendant.TrySetResult();
      descendantRelease.TrySetResult();
      siblingRelease.TrySetResult();
      await ShutdownAsync(manager, providers);
    }
  }

  [Fact]
  public async Task InterruptOfProviderPausedTreeFencesHealthyBranchBeforeNestedAssignmentStarts() {
    var nestedRegistered = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseStart = Signal();
    using var separateCancellation = new CancellationTokenSource();
    // Hold parent-to-child cancellation until the test permits it. Interrupt must signal
    // the healthy descendant directly, not rely on the primary's tool wait to unwind first.
    var holdDelegation = new HoldDelegationTool(separateCancellation.Token);
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    using var providers = await CreateProvidersAsync(store);
    ProviderConnection connection = Assert.Single(await providers.ListAsync());
    using var quotaClient = providers.CreateChatClient(connection);
    using var client = new ScriptedChatClient((request, cancellation) => PrepassOr(request, () =>
        request.LastUserText switch {
          "paused branch" => quotaClient.GetStreamingResponseAsync(request.Messages, request.Options, cancellation),
          "healthy sibling" => ToolBatch(cancellation, Delegate("nested", "late assignment")),
          "late assignment" => throw new InvalidOperationException("The nested assignment must not start."),
          _ => ToolBatch(cancellation, Delegate("paused", "paused branch"), new("healthy", "hold_delegation"))
        }, cancellation));
    var manager = new SessionManager(store, _ => client, [holdDelegation], Path.GetDirectoryName(database.Path)!,
        new ModelSelector(providers), async id => {
          if (store.Sessions.Read(id)!.OwningCallId != "nested")
            return;
          nestedRegistered.TrySetResult(id);
          await releaseStart.Task.WaitAsync(TestTimeout);
        });
    PrimarySession root = await manager.CreatePrimaryAsync();
    Guid run = await StartAsync(root, connection);
    try {
      Guid nestedId = await nestedRegistered.Task.WaitAsync(TestTimeout);
      var nested = Assert.IsType<SubagentSession>(await manager.Registry.FindOpenAsync(nestedId));
      var healthy = Assert.IsType<SubagentSession>(await manager.Registry.FindOpenAsync(nested.ParentSessionId));
      await WaitUntilAsync(async () => (await root.ReadSnapshotAsync()).Pauses is { Count: 1 });
      SessionSnapshot providerPause = await root.ReadSnapshotAsync();
      Assert.Equal(PauseReason.Quota, Assert.Single(providerPause.Pauses!).Reason);
      Assert.Equal(StopAction.Interrupt, providerPause.StopAction);
      Assert.Null(store.Snapshots.ReadPersisted(nestedId).UnsettledExecutionId);
      Assert.Equal(StopStatus.Stale, (await root.RequestStopAsync(run, StopAction.EndPaused)).Status);
      Assert.Equal(providerPause.Pauses, (await root.ReadSnapshotAsync()).Pauses);

      StopReceipt interrupt = await root.RequestStopAsync(run, StopAction.Interrupt);
      Assert.Equal(StopStatus.Requested, interrupt.Status);
      Assert.Equal(StopAction.Interrupt, interrupt.Action);
      Assert.NotNull(interrupt.InterruptId);
      using (await healthy.LockAsync()) {
        Assert.True(healthy.CurrentExecution!.IsStopping);
        Assert.True(healthy.CurrentExecution.IsDrainingInterrupt);
      }
      Assert.Equal(StopStatus.Stale, (await root.RequestStopAsync(run, StopAction.EndPaused)).Status);
      Assert.Equal(interrupt, await root.RequestStopAsync(run, StopAction.Interrupt));
      Assert.Null((await root.ReadSnapshotAsync()).StopAction);
      releaseStart.TrySetResult();
      SessionSnapshot paused = await WaitForPauseAsync(root, run);
      Assert.True(paused.CanContinue);
      Assert.Equal(StopAction.EndPaused, paused.StopAction);
      Assert.Equal(interrupt.InterruptId, paused.InterruptId);
      Assert.Equal(new SessionPause(PauseReason.Interrupted, null, null, 3), Assert.Single(paused.Pauses!));
      Assert.All(StoredExecutions.Read(database), saved => Assert.Null(saved.Outcome));
      Assert.DoesNotContain(StoredExecutions.Read(database), saved => saved.SessionId == nestedId);
      Assert.False(await manager.IsSubagentLiveAsync(nestedId));

      Assert.Equal(StopStatus.Stale, (await root.RequestStopAsync(run, StopAction.Interrupt)).Status);
      StopReceipt end = await root.RequestStopAsync(run, StopAction.EndPaused, expectedInterruptId: paused.InterruptId);
      Assert.Equal(new StopReceipt(run, StopStatus.Requested, Action: StopAction.EndPaused), end);
      Assert.Equal(ExecutionOutcome.Cancelled, (await root.WaitForExecutionFinishAsync(run).WaitAsync(TestTimeout)).Outcome);
      Assert.Null((await root.ReadSnapshotAsync()).Pauses);
    } finally {
      releaseStart.TrySetResult();
      await separateCancellation.CancelAsync();
      await ShutdownAsync(manager, providers);
    }
  }

  [Fact]
  public async Task DescendantDrainFaultRevokesPrimaryPauseWhileSiblingIsStillJoining() {
    const string failure = "fixture child cancel failed";
    using var database = new TemporaryDatabase();
    var failingEntered = Signal();
    var heldEntered = Signal();
    var heldJoining = Signal();
    var releaseSibling = Signal();
    var releaseProvider = Signal();
    var releaseFault = Signal();
    Guid primaryId, run;
    ContinuationReceipt receipt;
    using var client = new ScriptedChatClient((request, token) => PrepassOr(request, () =>
        request.LastUserText switch {
          "faulting branch" => FaultOnCancellation(token),
          "held branch" => Paused(heldEntered, releaseProvider, token, heldJoining, releaseSibling),
          _ => ToolBatch(token, Delegate("faulting", "faulting branch"), Delegate("held", "held branch"))
        }, token));
    using (var store = UrdStore.Open(database.Path)) {
      using var providers = await CreateProvidersAsync(store);
      ProviderConnection connection = Assert.Single(await providers.ListAsync());
      var manager = new SessionManager(store, _ => client, [], Path.GetDirectoryName(database.Path)!,
          new ModelSelector(providers));
      var root = await manager.CreatePrimaryAsync();
      primaryId = root.Id;
      run = await StartAsync(root, connection);
      try {
        await Task.WhenAll(failingEntered.Task, heldEntered.Task).WaitAsync(TestTimeout);
        var published = Signal();
        using var observer = await root.SubscribeAsync(change => {
          if (change.Status == "needs-attention" && change.Pauses is null)
            published.TrySetResult();
        }, watched: false);
        StopReceipt interrupt = await root.RequestStopAsync(run, StopAction.Interrupt);
        Assert.Equal(StopAction.Interrupt, interrupt.Action);
        await heldJoining.Task.WaitAsync(TestTimeout);
        receipt = Assert.IsType<ContinuationReceipt>(await root.ContinueAsync(new(Guid.NewGuid(), 0, run,
            TestLlmSelection.Create(connection), ResumePaused: true, ExpectedInterruptId: interrupt.InterruptId)));
        Assert.Equal(receipt.OperationId, (await root.ReadSnapshotAsync()).PendingResumeOperationId);
        releaseFault.TrySetResult();
        await published.Task.WaitAsync(TestTimeout);
        Assert.Equal(StopStatus.Unavailable, (await root.RequestStopAsync(run, StopAction.Interrupt)).Status);
        SessionSnapshot fenced = await root.ReadSnapshotAsync();
        Assert.True(fenced.RequiresRecovery);
        Assert.True(fenced.StopRequested);
        Assert.Null(fenced.Pauses);
        Assert.Null(fenced.LastSettlement);
        Assert.False(fenced.CanContinue);
        Assert.Null(fenced.PendingResumeOperationId);
        Assert.Equal(receipt, await root.ReadContinuationReceiptAsync(receipt.OperationId));
        Assert.Equal(run, fenced.UnsettledExecutionId);
      } finally {
        releaseFault.TrySetResult();
        releaseSibling.TrySetResult();
        releaseProvider.TrySetResult();
        Exception shutdown = await Assert.ThrowsAnyAsync<Exception>(() => ShutdownAsync(manager, providers));
        Assert.Contains(failure, shutdown.ToString(), StringComparison.Ordinal);
      }
    }

    using var reopened = UrdStore.Open(database.Path);
    reopened.RecoverInterruptedExecutions();
    await using var restarted = new SessionManager(reopened, _ => client);
    PrimarySession recovered = await restarted.GetPrimaryAsync(primaryId);
    SessionSnapshot snapshot = await recovered.ReadSnapshotAsync();
    Assert.Null(snapshot.Pauses);
    Assert.Null(snapshot.UnsettledExecutionId);
    Assert.Equal(new SessionExecutionResult(run, ExecutionOutcome.Failed, snapshot.LastSettlement?.Error), snapshot.LastSettlement);
    Assert.Equal(receipt, await recovered.ReadContinuationReceiptAsync(receipt.OperationId));
    Assert.Null(await recovered.ContinueAsync(new(Guid.NewGuid(), snapshot.HistoryRevision, run,
        TestLlmSelection.Default, ResumePaused: true)));

    async IAsyncEnumerable<ChatResponseUpdate> FaultOnCancellation([EnumeratorCancellation] CancellationToken token) {
      token.Register(() => {
        releaseFault.Task.WaitAsync(TestTimeout).GetAwaiter().GetResult();
        throw new InvalidOperationException(failure);
      });
      yield return Text("working");
      failingEntered.TrySetResult();
      await Task.Delay(Timeout.InfiniteTimeSpan, token);
    }
  }

  [Fact]
  public async Task InProcessRejoinAcceptsANewAskWithoutRevivingOldAsks() {
    const string oldPrompt = "old unanswered question";
    const string newPrompt = "question for the rejoined child";
    const string answer = "answer after resume";
    const string childTask = "wait for a question";
    var initial = Signal();
    var resumed = Signal();
    var release = Signal();
    int childRequests = 0;
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    using var providers = await CreateProvidersAsync(store);
    ProviderConnection connection = Assert.Single(await providers.ListAsync());
    using var client = new ScriptedChatClient((request, cancellation) => PrepassOr(request, () => {
      if (request.Messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>()
          .Any(result => result.CallId != "ready"))
        return Complete(cancellation);
      if (request.Messages.Any(message => message.Text.Contains(newPrompt, StringComparison.Ordinal))) {
        Assert.DoesNotContain(request.Messages, message => message.Text.Contains(oldPrompt, StringComparison.Ordinal));
        return ToolBatch(cancellation, new FunctionCallContent("answer", "answer_agent",
            new Dictionary<string, object?> { ["answer"] = answer }));
      }
      if (request.LastUserText == childTask)
        return WaitForQuestion(cancellation);
      return ToolBatch(cancellation, Delegate("child", childTask));
    }, cancellation));
    var manager = new SessionManager(store, _ => client, [], Path.GetDirectoryName(database.Path)!,
        new ModelSelector(providers));
    PrimarySession root = await manager.CreatePrimaryAsync();
    var asker = await manager.CreatePrimaryAsync();
    Guid run = await StartAsync(root, connection);
    using var deadline = new CancellationTokenSource(TestTimeout);
    try {
      await initial.Task.WaitAsync(TestTimeout);
      Guid childId = Assert.Single(StoredExecutions.Read(database), saved => saved.SessionId != root.Id).SessionId;
      await WaitUntilAsync(() => Task.FromResult(store.Sessions.ReadAgentTitle(childId).Title is not null));
      string title = store.Sessions.ReadAgentTitle(childId).Title!;
      var original = Assert.IsType<SubagentSession>(await manager.Registry.FindOpenAsync(childId));
      Task<AgentQuestionResult> oldAsk = ((IAgentQuestions)manager).AskAgentAsync(Caller("old"), title, oldPrompt,
          wake: true, deadline.Token);
      await WaitUntilAsync(() => Task.FromResult(manager.Questions.Queued(childId).Count == 1));
      Assert.Equal(StopStatus.Requested, (await root.RequestStopAsync(run)).Status);
      SessionSnapshot paused = await WaitForPauseAsync(root, run);
      Assert.Equal(AgentQuestions.RecipientFinished, (await oldAsk.WaitAsync(TestTimeout)).Error);

      var resume = new ContinuationSubmission(Guid.NewGuid(), 0, run, TestLlmSelection.Create(connection),
          ResumePaused: true, ExpectedInterruptId: paused.InterruptId);
      Assert.Equal(run, Assert.IsType<ContinuationReceipt>(await root.ContinueAsync(resume)).ExecutionId);
      await resumed.Task.WaitAsync(TestTimeout);
      ActivityNode recovery = Assert.IsType<ActivityNode>(await manager.ReadActivityAsync(root.Id, run));
      ActivityCall rejoined = Assert.Single(recovery.Calls);
      Assert.False(rejoined.CanCancel);
      Assert.False(await manager.RequestCancelActivityCallAsync(root.Id, run, root.Id, run, rejoined.RequestId, rejoined.CallId));
      Assert.NotSame(original, await manager.Registry.FindOpenAsync(childId));
      Assert.Empty(manager.Questions.Queued(childId));
      AgentQuestionResult stale = await original.Questions.QueueQuestionAsync(Caller("stale"), oldPrompt, wake: false,
          deadline.Token);
      Assert.Contains("not accepting work", stale.Error, StringComparison.Ordinal);
      Task<AgentQuestionResult> ask = ((IAgentQuestions)manager).AskAgentAsync(Caller("new"), title, newPrompt,
          wake: true, deadline.Token);
      await WaitUntilAsync(() => Task.FromResult(ask.IsCompleted || manager.Questions.Queued(childId).Count != 0));
      Assert.Equal(newPrompt, Assert.Single(manager.Questions.Queued(childId)).Prompt);
      release.TrySetResult();
      Assert.Equal(new AgentQuestionResult(answer, null), await ask.WaitAsync(TestTimeout));
      Assert.Equal(ExecutionOutcome.Completed, (await root.WaitForExecutionFinishAsync(run).WaitAsync(TestTimeout)).Outcome);
    } finally {
      release.TrySetResult();
      await ShutdownAsync(manager, providers);
    }

    HarnessToolContext Caller(string callId) => new(asker.Id, Guid.NewGuid(), callId,
        new ToolSessionServices(store.Sessions, manager, manager)) { RequestId = Guid.NewGuid() };

    async IAsyncEnumerable<ChatResponseUpdate> WaitForQuestion([EnumeratorCancellation] CancellationToken cancellation) {
      yield return Text("waiting for a question");
      (Interlocked.Increment(ref childRequests) == 1 ? initial : resumed).TrySetResult();
      await release.Task.WaitAsync(cancellation);
      // Keep task work after this reply; a tool-free final would close the bounded child.
      yield return new() {
        Contents = [new FunctionCallContent("ready", "list_agents")], FinishReason = ChatFinishReason.ToolCalls
      };
    }
  }

  private static async Task<ProviderManager> CreateProvidersAsync(UrdStore store) {
    const string model = "fixture-model";
    var providers = new ProviderManager(store, () => new Uri("http://127.0.0.1:1234/auth/callback"),
        new ControlledProviderHandler((request, _) => Task.FromResult(request.Method == HttpMethod.Get
            ? new HttpResponseMessage(HttpStatusCode.OK) {
              Content = JsonContent.Create(new { @object = "list", data = new[] { new { id = model, @object = "model" } } })
            }
            : new HttpResponseMessage(HttpStatusCode.TooManyRequests) {
              Content = new StringContent("""{"error":{"code":"insufficient_quota"}}""")
            })));
    try {
      ProviderConnection connection = await providers.AddCustomAsync(new("live tree fixture", LlmApi.OpenAIResponses,
          new Uri("https://fixture.invalid/v1/"), AuthenticationMethod.None));
      await providers.RefreshModelCatalogAsync(connection.Id).WaitAsync(TestTimeout);
      new PreferenceManager(store).SetBucketModels(ModelBucket.Small, [new(connection.Id, model)]);
      return providers;
    } catch {
      await providers.ShutdownAsync().WaitAsync(TestTimeout);
      providers.Dispose();
      throw;
    }
  }

  private static async Task ShutdownAsync(SessionManager manager, ProviderManager providers) {
    try {
      await manager.ShutdownSessionsAsync().WaitAsync(TestTimeout);
    } finally {
      await providers.ShutdownAsync().WaitAsync(TestTimeout);
    }
  }

  private static async Task<Guid> StartAsync(PrimarySession root, ProviderConnection connection) {
    UserMessageReceipt receipt = await root.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, "delegate",
        TestLlmSelection.Create(connection)));
    return Assert.IsType<Guid>(receipt.ExecutionId);
  }

  private static FunctionCallContent Delegate(string callId, string task) => new(callId, "subagent",
      new Dictionary<string, object?> { ["bucket"] = "small", ["includeUserInput"] = false, ["task"] = task });

  private static IAsyncEnumerable<ChatResponseUpdate> PrepassOr(ScriptedRequest request,
      Func<IAsyncEnumerable<ChatResponseUpdate>> conversation, CancellationToken token) => request.Purpose switch {
    "title" => TextUpdates(["Tree fixture"], token),
    "conversation" => conversation(),
    _ => TextUpdates([PrepassTolerantChatClient.KeepAll(request.Messages)], token)
  };

  private sealed class HoldDelegationTool(CancellationToken separateCancellation) : HarnessTool {
    public override string Name => "hold_delegation";
    public override string Description => "Runs a fixture child with separate cancellation.";
    public override ToolRelevance RelevantWhen => ToolRelevance.Always;
    public override JsonElement ParametersSchema { get; } = JsonSerializer.SerializeToElement(new { type = "object" });

    public override async Task<ToolOutput> RunAsync(JsonElement arguments, HarnessToolContext context,
        CancellationToken cancellation) => SubagentTool.FormatReport(await context.Sessions.RunSubagentAsync(context,
            new("small", false, "healthy sibling"), separateCancellation));
  }

  private static async Task WaitUntilAsync(Func<Task<bool>> ready) {
    using var timeout = new CancellationTokenSource(TestTimeout);
    while (!await ready())
      await Task.Delay(10, timeout.Token);
  }
}
