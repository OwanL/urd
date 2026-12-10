using System.Net;
using System.Net.Http.Json;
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

public sealed class PausedExecutionRecoveryTests {
  private const string ChildTask = "recover the first branch";
  private const string OtherTask = "recover the second branch";
  private const string NestedTask = "recover a nested branch";
  private const string SaveFailure = "recovered report save rejected by fixture";

  [Fact]
  public Task StopImmediatelyAfterRestartCancelsTheSavedTreeWithoutStartingWork() => WithPausedTreeAsync(async tree => {
    var changes = new List<SessionChange>();
    using var subscription = await tree.Primary.SubscribeAsync(changes.Add, watched: true);
    Assert.Single((await tree.Primary.ReadSnapshotAsync()).Pauses!);
    Assert.Equal(StopStatus.Requested, (await tree.Primary.RequestStopAsync(tree.RunId)).Status);
    Assert.Equal(new StopReceipt(tree.RunId, StopStatus.Settled, ExecutionOutcome.Cancelled),
        await tree.Primary.RequestStopAsync(tree.RunId));
    Assert.Contains(changes, change => change.Status == "idle" && change.Pauses is null);
    await AssertStoppedWithoutStartingAsync(tree);
  });

  [Fact]
  public Task EditOfAnInterruptedTreeAfterRestartDoesNotResumeOrDiscardIt() => WithPausedTreeAsync(async tree => {
    SessionSnapshot original = await tree.Primary.ReadSnapshotAsync();
    var page = await tree.Primary.Transcript.ReadHistoryAsync(new(TranscriptHistoryMode.Latest, original.HistoryRevision));
    MessageRef target = Assert.Single(page.Entries, entry => entry.Entry.Kind == TranscriptEntryKind.User).Text!.From.Message;
    var edit = new MessageEditSubmission(Guid.NewGuid(), target, "replacement", tree.Selection);

    await Assert.ThrowsAsync<UserMessageConflictException>(() => tree.Primary.EditUserMessageAsync(edit).WaitAsync(TestTimeout));
    Assert.Null(await tree.Primary.ReadMessageEditReceiptAsync(edit.OperationId));
    SessionSnapshot unchanged = await tree.Primary.ReadSnapshotAsync();
    Assert.Equal(original.HistoryRevision, unchanged.HistoryRevision);
    Assert.Equal(tree.RunId, unchanged.UnsettledExecutionId);
    Assert.Equal(original.Pauses, unchanged.Pauses);
    Assert.True(unchanged.CanContinue);
    Assert.Equal(0, tree.ProviderSends());
    Assert.Equal(0, tree.ChatRequests());
    Assert.Equal(1, tree.ToolStarts());
  });

  [Fact]
  public Task QueuedPromptWaitsForContinueAfterRestartAndUsesTheSavedModel() => WithPausedTreeAsync(async tree => {
    SessionSnapshot paused = await tree.Primary.ReadSnapshotAsync();
    Assert.Equal(tree.RunId, paused.UnsettledExecutionId);
    Assert.Equal(new SessionPause(PauseReason.Interrupted, null, null, 2), Assert.Single(paused.Pauses!));
    Assert.Equal(0, tree.ChatRequests());

    var direct = new UserMessageSubmission(Guid.NewGuid(), 0, "direct send", tree.Selection);
    Assert.Equal(MessageRefusalReason.Stopping, (await tree.Primary.SubmitUserMessageAsync(direct)).RefusalReason);

    var prompt = new UserMessageSubmission(Guid.NewGuid(), 0, "new steering", tree.Selection);
    Assert.Equal(PromptQueueStatus.Queued, (await tree.Primary.QueuePromptAsync(prompt)).Status);
    PromptQueueView queue = await tree.Primary.ReadPromptQueueAsync();
    Assert.True(queue.Held);
    Assert.Equal(prompt, Assert.Single(queue.Entries).Submission);
    Assert.Equal(0, tree.ChatRequests());

    await tree.ResumeAsync();
    Assert.Equal(ExecutionOutcome.Completed, (await tree.FinishAsync()).Outcome);
    Assert.Null((await tree.Primary.ReadSnapshotAsync()).Pauses);
    UserMessageReceipt accepted = Assert.IsType<UserMessageReceipt>(await tree.Primary.ReadUserMessageReceiptAsync(prompt.SubmissionId));
    Assert.Equal(MessageAcceptance.Accepted, accepted.Acceptance);
    Assert.Equal(tree.RunId, accepted.ExecutionId);
    var lastRequest = tree.Client.LastRequest;
    Assert.Contains(lastRequest, message => message.Text == "queued steering");
    Assert.Contains(lastRequest, message => message.Text == prompt.Text);
    Assert.Equal(tree.Selection.ModelId, tree.Client.Options[^1]!.ModelId);
    Assert.Equal(1, tree.ToolStarts());
  }, recoveredReport: token => TextUpdates(["recovered child report"], token));

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task InterruptOrShutdownBetweenChildRegistrationAndStartLeavesTheSavedChildUnstarted(bool shutdown) {
    var registered = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = Signal();
    await WithPausedTreeAsync(async tree => {
      await tree.ResumeAsync();
      Task? shuttingDown = null;
      try {
        Guid child = await registered.Task.WaitAsync(TestTimeout);
        Assert.True(await tree.Manager.IsSubagentLiveAsync(child));
        var owner = new ExecutionIdentity(tree.Primary.Id, tree.RunId, 0);
        if (shutdown) {
          // Hold the session guard so shutdown can close registry admission but cannot signal
          // execution cancellation or set the owner's stopping flag before this probe.
          using var held = await tree.Primary.LockAsync();
          shuttingDown = tree.Manager.ShutdownSessionsAsync();
          Assert.Null(await ProbeAdmissionAsync(tree.Manager, owner));
        } else {
          Assert.Equal(StopStatus.Requested, (await tree.Primary.RequestStopAsync(tree.RunId)).Status);
          Assert.Null(await ProbeAdmissionAsync(tree.Manager, owner));
        }
      } finally {
        release.TrySetResult();
      }
      if (shuttingDown is not null)
        await shuttingDown.WaitAsync(TestTimeout);
      SessionSnapshot paused = await WaitForPauseAsync(tree.Primary, tree.RunId);
      Assert.Equal(shutdown, paused.AdmissionFenced);
      Assert.Equal(!shutdown, paused.CanContinue);
      Assert.Equal(new SessionPause(PauseReason.Interrupted, null, null, 2), Assert.Single(paused.Pauses!));
      StoredExecution savedChild = Assert.Single(StoredExecutions.Read(tree.Database), run => run.SessionId != tree.Primary.Id);
      Assert.Null(savedChild.Outcome);
      Assert.False(await tree.Manager.IsSubagentLiveAsync(savedChild.SessionId));
      Assert.Equal(1, tree.ToolStarts());
      Assert.Equal(0, tree.ProviderSends());
    }, beforeStart: child => {
      registered.TrySetResult(child);
      return release.Task.WaitAsync(TestTimeout);
    });
  }

  [Fact]
  public Task RecoveredChildAdmissionChecksANestedAncestorBeforeCancellationReachesTheParent() {
    var grandchildRegistered = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = Signal();
    int registrations = 0;
    return WithPausedTreeAsync(async tree => {
      try {
        await tree.ResumeAsync();
        Guid grandchildId = await grandchildRegistered.Task.WaitAsync(TestTimeout);
        var registry = tree.Manager.Registry;
        var grandchild = Assert.IsType<SubagentSession>(await registry.FindOpenAsync(grandchildId));
        var parent = Assert.IsType<SubagentSession>(await registry.FindOpenAsync(grandchild.ParentSessionId));
        ExecutionIdentity owner;
        using (await parent.LockAsync())
          owner = parent.Recorder.Identity;
        Assert.Same(grandchild, await registry.WithChildAdmissionAsync<SubagentSession>(owner,
            () => Task.FromResult<SubagentSession?>(grandchild), CancellationToken.None).WaitAsync(TestTimeout));

        // Mark only the root as suspending, before signalling anyone's cancellation. The
        // immediate owner is still eligible in isolation, so checking only that owner fails.
        using (await tree.Primary.LockAsync())
          tree.Primary.CurrentExecution!.BeginInterruptDrain();
        Assert.Null(await ProbeAdmissionAsync(tree.Manager, owner));
      } finally {
        Task shutdown = tree.Manager.ShutdownSessionsAsync();
        release.TrySetResult();
        await shutdown.WaitAsync(TestTimeout);
      }
      Assert.Equal(0, tree.ProviderSends());
    }, nested: true, beforeStart: child => {
      if (Interlocked.Increment(ref registrations) != 2)
        return Task.CompletedTask;
      grandchildRegistered.TrySetResult(child);
      return release.Task.WaitAsync(TestTimeout);
    });
  }

  private static Task<SubagentSession?> ProbeAdmissionAsync(SessionManager manager, ExecutionIdentity owner) =>
      manager.Registry.WithChildAdmissionAsync<SubagentSession>(owner,
          () => throw new InvalidOperationException("The admission fence allowed the child to start."),
          CancellationToken.None).WaitAsync(TestTimeout);

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task ARecoveredReportSaveFaultCancelsAndJoinsAStillPausedSibling(bool background) {
    var reportStreaming = Signal();
    var finishReport = Signal();
    await WithPausedTreeAsync(async tree => {
      tree.Database.Execute($"""
        CREATE TRIGGER fail_second_report BEFORE UPDATE OF result_json ON execution_tools
        WHEN OLD.call_id = 'second-child' AND NEW.result_json IS NOT NULL
        BEGIN SELECT RAISE(ABORT, '{SaveFailure}'); END;
        """);
      try {
        await tree.ResumeAsync();
        await reportStreaming.Task.WaitAsync(TestTimeout);
        await WaitUntilAsync(async () => (await tree.Primary.ReadSnapshotAsync()).Pauses is { Count: 1 });
        StoredTool sibling = Assert.Single(StoredTools.Read(tree.Database), tool => tool.CallId == "first-child");
        Assert.Equal(background, sibling.Background);
        Assert.Null(sibling.Outcome);
        finishReport.TrySetResult();

        Exception fault = await Assert.ThrowsAnyAsync<Exception>(() => tree.FinishAsync());
        Assert.Contains(SaveFailure, fault.ToString(), StringComparison.Ordinal);
        Assert.True((await tree.Primary.ReadSnapshotAsync()).RequiresRecovery);
        var children = StoredExecutions.Read(tree.Database).Where(run => run.SessionId != tree.Primary.Id).ToArray();
        Assert.Equal(2, children.Length);
        Assert.Single(children, child => child.Outcome == ExecutionOutcome.Completed);
        Assert.Single(children, child => child.Outcome == ExecutionOutcome.Cancelled);
        foreach (StoredExecution child in children)
          Assert.False(await tree.Manager.IsSubagentLiveAsync(child.SessionId));
      } finally {
        finishReport.TrySetResult();
      }
    }, twoChildren: true, firstChildBackground: background, recoveredReport: token => Paused(reportStreaming, finishReport, token),
        expectedShutdownError: SaveFailure);
  }

  [Fact]
  public async Task AChildCancelledDuringRejoinIsCancelledInTheParentsToolResult() {
    var streaming = Signal();
    var release = Signal();
    try {
      await WithPausedTreeAsync(async tree => {
        await tree.ResumeAsync();
        await streaming.Task.WaitAsync(TestTimeout);
        StoredExecution run = Assert.Single(StoredExecutions.Read(tree.Database), run => run.SessionId != tree.Primary.Id);
        SubagentSession child = Assert.IsType<SubagentSession>(await tree.Manager.Registry.FindOpenAsync(run.SessionId));
        Assert.Equal(StopStatus.Requested, (await child.RequestStopAsync(run.ExecutionId)).Status);
        Assert.Equal(ExecutionOutcome.Completed, (await tree.FinishAsync()).Outcome);
        Assert.Equal(ExecutionOutcome.Cancelled,
            Assert.Single(StoredExecutions.Read(tree.Database), saved => saved.ExecutionId == run.ExecutionId).Outcome);
        StoredTool result = Assert.Single(StoredTools.Read(tree.Database), tool => tool.CallId == "first-child");
        Assert.Equal(ExecutionOutcome.Cancelled, result.Outcome);
        Assert.Contains("The subagent task was cancelled.", result.ResultJson, StringComparison.Ordinal);
      }, recoveredReport: token => Paused(streaming, release, token));
    } finally {
      release.TrySetResult();
    }
  }

  [Fact]
  public Task ARecoveredChildReportUsesTheSameOutputCapAndSpillAsALiveTool() {
    string oversized = new('r', ToolOutputLimits.MaxBytes + 4096);
    return WithPausedTreeAsync(async tree => {
      await tree.ResumeAsync();
      Assert.Equal(ExecutionOutcome.Completed, (await tree.FinishAsync()).Outcome);
      var saved = Assert.Single(StoredTools.Read(tree.Database), tool => tool.CallId == "first-child");
      using JsonDocument result = JsonDocument.Parse(saved.ResultJson!);
      string text = result.RootElement.GetProperty("text").GetString()!;
      const string prefix = "[Output truncated. Full output: ";
      Assert.StartsWith(prefix, text, StringComparison.Ordinal);
      string spill = text[prefix.Length..text.IndexOf("]\n", StringComparison.Ordinal)];
      try {
        Assert.True(ToolOutputLimit.Fits(text));
        Assert.Equal(oversized, await File.ReadAllTextAsync(spill));
        Assert.Equal(1, tree.ToolStarts());
        Assert.Equal(0, tree.ProviderSends());
      } finally {
        File.Delete(spill);
      }
    }, recoveredReport: token => TextUpdates([oversized], token));
  }

  private static async Task AssertStoppedWithoutStartingAsync(PausedTree tree) {
    Assert.Equal(ExecutionOutcome.Cancelled, (await tree.FinishAsync()).Outcome);
    SessionSnapshot snapshot = await tree.Primary.ReadSnapshotAsync();
    Assert.Null(snapshot.UnsettledExecutionId);
    Assert.Null(snapshot.Pauses);
    Assert.False(snapshot.AdmissionFenced);
    var child = Assert.Single(StoredExecutions.Read(tree.Database), run => run.SessionId != tree.Primary.Id);
    Assert.Equal(ExecutionOutcome.Cancelled, child.Outcome);
    Assert.False(await tree.Manager.IsSubagentLiveAsync(child.SessionId));
    StoredTool completed = Assert.Single(StoredTools.Read(tree.Database), tool => tool.CallId == "effect");
    Assert.Equal(tree.CompletedEffect, completed);
    StoredTool uncertain = Assert.Single(StoredTools.Read(tree.Database), tool => tool.CallId == "first-child");
    Assert.Equal(ExecutionOutcome.Cancelled, uncertain.Outcome);
    Assert.Contains("effects may have occurred", uncertain.Error, StringComparison.Ordinal);
    Assert.Equal(tree.QueuedInput.Submission.SubmissionId,
        Assert.Single((await tree.Primary.ReadNotSentInputsAsync()).Inputs).SubmissionId);
    Assert.Equal(tree.QueuedInput, await tree.Primary.ReadUserMessageReceiptAsync(tree.QueuedInput.Submission.SubmissionId));
    Assert.Equal(0, tree.ProviderSends());
    Assert.Equal(0, tree.ChatRequests());
    Assert.Equal(1, tree.ToolStarts());
  }

  private static async Task WithPausedTreeAsync(Func<PausedTree, Task> verify, bool twoChildren = false,
      Func<Guid, Task>? beforeStart = null, Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>>? recoveredReport = null,
      string? expectedShutdownError = null, bool nested = false, bool firstChildBackground = false) {
    const string model = "fixture-model";
    using var database = new TemporaryDatabase();
    string directory = Path.GetDirectoryName(database.Path)!;
    var firstSend = Signal();
    var releaseQuota = Signal();
    int effects = 0, sends = 0;
    bool restarted = false;
    IChatClient? providerClient = null;
    using var client = new ScriptedChatClient(Route);
    var effectTool = new TestAgentTool("lookup", (_, _, _) => {
      Interlocked.Increment(ref effects);
      return Task.FromResult(new ToolOutput("retained effect result", []));
    });
    Guid sessionId, runId, providerId;
    UserMessageReceipt queued;
    using (var store = UrdStore.Open(database.Path)) {
      using var providers = Providers(store);
      ProviderConnection connection = await providers.AddCustomAsync(new("paused child fixture", LlmApi.OpenAIResponses,
          new Uri("https://fixture.invalid/v1/"), AuthenticationMethod.None));
      providerId = connection.Id;
      await providers.RefreshModelCatalogAsync(providerId).WaitAsync(TestTimeout);
      new PreferenceManager(store).SetBucketModels(ModelBucket.Small, [new(providerId, model)]);
      using var initialClient = providers.CreateChatClient(connection);
      providerClient = initialClient;
      var sessions = new SessionManager(store, _ => client, [effectTool], directory, new ModelSelector(providers));
      try {
        PrimarySession parent = await sessions.CreatePrimaryAsync();
        sessionId = parent.Id;
        LlmSelection selection = TestLlmSelection.Create(connection);
        runId = Assert.IsType<Guid>((await parent.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, "delegate", selection))).ExecutionId);
        await firstSend.Task.WaitAsync(TestTimeout);
        queued = await parent.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, "queued steering", selection));
        Assert.Equal(runId, queued.ExecutionId);
        releaseQuota.TrySetResult();
        await WaitUntilAsync(async () => (await parent.ReadSnapshotAsync()).Pauses?.Sum(pause => pause.AgentCount)
            == (twoChildren ? 2 : 1));
      } finally {
        releaseQuota.TrySetResult();
        try {
          await sessions.ShutdownSessionsAsync().WaitAsync(TestTimeout);
        } finally {
          await providers.ShutdownAsync().WaitAsync(TestTimeout);
        }
      }
    }

    int initialRequests = client.Calls, initialSends = Volatile.Read(ref sends);
    var completedEffect = Assert.Single(StoredTools.Read(database), tool => tool.CallId == "effect");
    Assert.Equal(ExecutionOutcome.Completed, completedEffect.Outcome);
    using var reopened = UrdStore.Open(database.Path);
    reopened.RecoverInterruptedExecutions();
    restarted = true;
    using var restartedProviders = Providers(reopened);
    ProviderConnection saved = await restartedProviders.GetAsync(providerId);
    using var reopenedClient = restartedProviders.CreateChatClient(saved);
    providerClient = reopenedClient;
    var manager = new SessionManager(reopened, _ => client, [effectTool], directory, new ModelSelector(restartedProviders), beforeStart);
    try {
      PrimarySession primary = await manager.GetPrimaryAsync(sessionId);
      await verify(new PausedTree(database, manager, primary, runId, TestLlmSelection.Create(saved), queued, completedEffect, client,
          () => Volatile.Read(ref sends) - initialSends, () => client.Calls - initialRequests, () => Volatile.Read(ref effects)));
    } finally {
      try {
        await manager.ShutdownSessionsAsync().WaitAsync(TestTimeout);
      } catch (AggregateException fault) when (expectedShutdownError is not null &&
          fault.ToString().Contains(expectedShutdownError, StringComparison.Ordinal)) {
        // The driver retains the injected fault for shutdown to observe again.
      } finally {
        await restartedProviders.ShutdownAsync().WaitAsync(TestTimeout);
      }
    }

    ProviderManager Providers(UrdStore store) => new(store,
        () => new Uri("http://127.0.0.1:1234/auth/callback"), new ControlledProviderHandler(RespondAsync));

    async Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken cancellation) {
      if (request.Method == HttpMethod.Get) return new(HttpStatusCode.OK) {
        Content = JsonContent.Create(new { @object = "list", data = new[] { new { id = model, @object = "model" } } })
      };
      Interlocked.Increment(ref sends);
      firstSend.TrySetResult();
      await releaseQuota.Task.WaitAsync(cancellation);
      return new(HttpStatusCode.TooManyRequests) {
        Content = new StringContent("""{"error":{"code":"insufficient_quota"}}""")
      };
    }

    IAsyncEnumerable<ChatResponseUpdate> Route(ScriptedRequest request, CancellationToken token) {
      if (request.Purpose == "title") return TextUpdates(["Paused tree"], token);
      if (request.Purpose?.StartsWith("pruning.", StringComparison.Ordinal) == true)
        return TextUpdates([PrepassTolerantChatClient.KeepAll(request.Messages)], token);
      if (nested && request.LastUserText == ChildTask)
        return ToolBatch(token, Delegate("nested-child", NestedTask));
      if (request.LastUserText is ChildTask or OtherTask or NestedTask) {
        if (restarted && recoveredReport is not null && request.LastUserText == (twoChildren ? OtherTask : ChildTask))
          return recoveredReport(token);
        return providerClient!.GetStreamingResponseAsync(request.Messages, request.Options, token);
      }
      if (request.Messages.Any(message => message.Role == ChatRole.Tool))
        return Complete(token);
      FunctionCallContent completed = new("effect", "lookup", new Dictionary<string, object?>());
      FunctionCallContent firstChild = Delegate("first-child", ChildTask, firstChildBackground);
      FunctionCallContent[] calls = twoChildren ? [completed, firstChild, Delegate("second-child", OtherTask)] : [completed, firstChild];
      return ToolBatch(token, calls);
    }
  }

  private static FunctionCallContent Delegate(string id, string task, bool background = false) =>
      new(id, "subagent", new Dictionary<string, object?> {
        ["bucket"] = "small", ["includeUserInput"] = false, ["task"] = task, ["background"] = background
      });

  private static async Task WaitUntilAsync(Func<Task<bool>> condition) {
    using var timeout = new CancellationTokenSource(TestTimeout);
    while (!await condition())
      await Task.Delay(10, timeout.Token);
  }

  private sealed record PausedTree(TemporaryDatabase Database, SessionManager Manager, PrimarySession Primary, Guid RunId,
      LlmSelection Selection, UserMessageReceipt QueuedInput, StoredTool CompletedEffect, ScriptedChatClient Client, Func<int> ProviderSends,
      Func<int> ChatRequests, Func<int> ToolStarts) {
    internal Task<SessionExecutionResult> FinishAsync() => Primary.WaitForExecutionFinishAsync(RunId).WaitAsync(TestTimeout);
    internal async Task ResumeAsync() {
      SessionSnapshot paused = await Primary.ReadSnapshotAsync();
      var resume = new ContinuationSubmission(Guid.NewGuid(), 0, RunId, Selection,
          ResumePaused: true, ExpectedInterruptId: paused.InterruptId);
      Assert.Equal(RunId, Assert.IsType<ContinuationReceipt>(await Primary.ContinueAsync(resume)).ExecutionId);
    }
  }
}
