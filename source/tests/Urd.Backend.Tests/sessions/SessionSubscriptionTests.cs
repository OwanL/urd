using System.Collections.Concurrent;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.Tools;
using Xunit;
using static Urd.Backend.Tests.Support.ScriptedResponses;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Sessions;

public sealed class SessionSubscriptionTests {
  [Fact]
  public async Task ThrowingObserverDoesNotInterruptOtherObserversOrSettlement() {
    using var client = new ScriptedChatClient(Complete);
    await using var fixture = new ExecutionFixture(client);
    var healthyChanges = new ConcurrentQueue<SessionChange>();
    using IDisposable throwingSubscription = await fixture.Session.SubscribeAsync(
        _ => throw new InvalidOperationException("Subscriber failed."), watched: true);
    using IDisposable healthySubscription = await fixture.Session.SubscribeAsync(healthyChanges.Enqueue, watched: false);

    Guid executionId = await fixture.StartExecutionAsync("hello");
    SessionExecutionResult result = await fixture.Session.WaitForExecutionFinishAsync(executionId).WaitAsync(TestTimeout);

    Assert.Equal(ExecutionOutcome.Completed, result.Outcome);
    Assert.Contains(healthyChanges, change => change.Status == "running");
    Assert.Equal("idle", healthyChanges.Last().Status);
  }

  [Fact]
  public async Task DisposalIsIdempotentAndUnobservedChangesAdvanceVersion() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    using var client = new ScriptedChatClient(_ => throw new InvalidOperationException("No request expected."));
    var manager = new SessionManager(store, _ => client);
    PrimarySession session = await manager.CreatePrimaryAsync();
    var changes = new ConcurrentQueue<SessionChange>();
    IDisposable subscription = await session.SubscribeAsync(changes.Enqueue, watched: false);
    int initialCount = changes.Count;

    subscription.Dispose();
    subscription.Dispose();
    await session.StopAcceptingUserMessagesAsync();
    Assert.Equal(initialCount, changes.Count);

    using IDisposable laterSubscription = await session.SubscribeAsync(changes.Enqueue, watched: false);
    Assert.Equal(new SessionChange(session.Id, 1, "fenced"), changes.Last());
  }

  [Fact]
  public async Task RegistrationDeliversStatusAndWatchedChangeAtOneVersion() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    using var client = new ScriptedChatClient(_ => throw new InvalidOperationException("No request expected."));
    var manager = new SessionManager(store, _ => client);
    PrimarySession session = await manager.CreatePrimaryAsync();
    var changes = new ConcurrentQueue<SessionChange>();

    using IDisposable subscription = await session.SubscribeAsync(changes.Enqueue, watched: true);

    SessionChange[] initial = changes.ToArray();
    Assert.Equal(2, initial.Length);
    Assert.All(initial, change => Assert.Equal(session.Id, change.SessionId));
    Assert.Equal(new SessionChange(session.Id, 0, "idle"), initial[0]);
    Assert.Equal(new SessionChange(session.Id, 0), initial[1]);

    await session.StopAcceptingUserMessagesAsync();
    SessionChange[] fenced = changes.ToArray();
    Assert.Equal(new SessionChange(session.Id, 1, "fenced"), fenced[^2]);
    Assert.Equal(new SessionChange(session.Id, 1, StructureVersion: 1, SnapshotVersion: 1), fenced[^1]);
  }

  [Fact]
  public async Task UnwatchedObserverReceivesOnlyInitialAndChangedStatuses() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    using var client = new ScriptedChatClient(_ => throw new InvalidOperationException("No request expected."));
    var manager = new SessionManager(store, _ => client);
    PrimarySession session = await manager.CreatePrimaryAsync();
    var changes = new ConcurrentQueue<SessionChange>();

    using IDisposable subscription = await session.SubscribeAsync(changes.Enqueue, watched: false);
    await session.StopAcceptingUserMessagesAsync();

    Assert.Equal(new[] {
      new SessionChange(session.Id, 0, "idle"),
      new SessionChange(session.Id, 1, "fenced")
    }, changes.ToArray());
  }

  [Fact]
  public async Task AcceptedOutputAndSettlementEachAdvanceTheWatchedVersion() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    using var client = new ScriptedChatClient(ScriptedResponses.Complete);
    var manager = new SessionManager(store, _ => client);
    PrimarySession session = await manager.CreatePrimaryAsync();
    var changes = new ConcurrentQueue<SessionChange>();
    using IDisposable subscription = await session.SubscribeAsync(changes.Enqueue, watched: true);

    UserMessageReceipt receipt = await session.SubmitUserMessageAsync(
        new(Guid.NewGuid(), 0, "hello", TestLlmSelection.Default));
    await session.WaitForExecutionFinishAsync(receipt.ExecutionId!.Value).WaitAsync(TestTimeout);

    SessionChange[] notifications = changes.ToArray();
    SessionChange[] statuses = notifications.Where(change => change.Status is not null).ToArray();
    Assert.Equal(new[] { "idle", "running", "idle" }, StatusTransitions(statuses));
    Assert.All(statuses, status => Assert.Contains(notifications,
        change => change.Status is null && change.Version == status.Version));
    Assert.All(notifications.Zip(notifications.Skip(1)), pair =>
        Assert.True(pair.First.Version <= pair.Second.Version));
    Assert.Equal("idle", notifications[^2].Status);
    Assert.Null(notifications[^1].Status);
    Assert.Equal(notifications[^2].Version, notifications[^1].Version);
    Assert.True(notifications[^1].Version > notifications[0].Version);
  }

  [Fact]
  public async Task WatchedObserverReceivesToolPendingStopAndSettlementChanges() {
    var toolEntered = Signal();
    var toolRelease = Signal();
    async Task<int> WaitForRelease(int value) {
      toolEntered.TrySetResult();
      await toolRelease.Task;
      return value;
    }

    var client = new ScriptedChatClient(token => ToolBatch(token,
        new FunctionCallContent("call", "wait", new Dictionary<string, object?> { ["value"] = 7 })));
    await using var fixture = new ExecutionFixture(client, [AIFunctionFactory.Create(WaitForRelease, name: "wait")]);
    var watched = new ConcurrentQueue<SessionChange>();
    var unwatched = new ConcurrentQueue<SessionChange>();
    using IDisposable watchedSubscription = await fixture.Session.SubscribeAsync(watched.Enqueue, watched: true);
    using IDisposable unwatchedSubscription = await fixture.Session.SubscribeAsync(unwatched.Enqueue, watched: false);
    long versionAtStop = watched.Last().Version;

    try {
      Guid executionId = await fixture.StartExecutionAsync("start");
      await toolEntered.Task.WaitAsync(TestTimeout);
      long runningVersion = watched.First(change => change.Status == "running").Version;
      StoredTool runningTool = Assert.Single(StoredTools.Read(fixture.Database));
      Assert.Equal("call", runningTool.CallId);
      Assert.Equal("wait", runningTool.Name);
      Assert.True(runningTool.Started);
      Assert.Null(runningTool.Outcome);
      long versionBeforePending = watched.Last().Version;
      Assert.True(versionBeforePending > runningVersion);

      var pending = new UserMessageSubmission(Guid.NewGuid(), 0, "pending", TestLlmSelection.Default);
      UserMessageReceipt receipt = await fixture.Session.SubmitUserMessageAsync(pending);
      Assert.Equal(MessageAcceptance.Accepted, receipt.Acceptance);
      Assert.Equal(executionId, receipt.ExecutionId);
      SessionSnapshot pendingSnapshot = await fixture.Session.ReadSnapshotAsync();
      Assert.Contains(pendingSnapshot.PendingInputs, input => input.SubmissionId == pending.SubmissionId);
      Assert.True(watched.Last().Version > versionBeforePending);
      long versionBeforeStop = watched.Last().Version;

      Assert.Equal(StopStatus.Requested,
          (await fixture.Session.RequestStopAsync(executionId).WaitAsync(TestTimeout)).Status);
      SessionSnapshot stoppingSnapshot = await fixture.Session.ReadSnapshotAsync();
      Assert.True(stoppingSnapshot.StopRequested);
      Assert.Equal(executionId, stoppingSnapshot.UnsettledExecutionId);
      Assert.Equal("paused", unwatched.Last().Status);
      Assert.True(watched.Last().Version > versionBeforeStop);
      versionAtStop = watched.Last().Version;

      toolRelease.TrySetResult();
      await EndInterruptedExecutionAsync(fixture.Session, executionId);
    } finally {
      toolRelease.TrySetResult();
    }

    StoredTool completedTool = Assert.Single(StoredTools.Read(fixture.Database));
    Assert.True(completedTool.Started);
    Assert.Equal(ExecutionOutcome.Failed, completedTool.Outcome);
    Assert.NotNull(completedTool.ResultJson);

    SessionChange[] changes = watched.ToArray();
    // Row-facts invalidation is a same-version hint, not a new session change.
    SessionChange[] watchedChanges = changes.Where(change => change is { Status: null, RowFactsDirty: false }).ToArray();
    Assert.All(watchedChanges.Zip(watchedChanges.Skip(1)), pair =>
        Assert.True(pair.First.Version < pair.Second.Version));
    SessionChange[] statuses = changes.Where(change => change.Status is not null).ToArray();
    Assert.Equal(new[] { "idle", "running", "paused", "idle" }, StatusTransitions(statuses));
    Assert.All(statuses, status => Assert.Contains(watchedChanges, change => change.Version == status.Version));
    long settledVersion = statuses[^1].Version;
    Assert.Contains(watchedChanges, change => change.Version > versionAtStop && change.Version < settledVersion);
    Assert.Equal(settledVersion, watchedChanges[^1].Version);
    Assert.Equal(settledVersion, watchedChanges[^1].StructureVersion);
    Assert.Equal(new[] { "idle", "running", "paused", "idle" }, StatusTransitions(unwatched));
    Assert.All(unwatched, change => Assert.NotNull(change.Status));
  }

  [Fact]
  public async Task ToolProgressIsTransientBoundedAndDeliveredOnlyToWatchedObservers() {
    var entered = Signal();
    var release = Signal();
    string largeOutput = new('x', 60 * 1024);
    var tool = new TestAgentTool("progress", async (_, context, cancellation) => {
      context.ReportProgress(new ToolOutput("partial", []));
      context.ReportProgress(new ToolOutput(largeOutput, []));
      entered.TrySetResult();
      await release.Task.WaitAsync(cancellation);
      return new ToolOutput("finished", []);
    });
    int requests = 0;
    var client = new ScriptedChatClient(token => Interlocked.Increment(ref requests) == 1
        ? ToolBatch(token, new FunctionCallContent("progress-call", "progress", new Dictionary<string, object?>()))
        : Complete(token));
    await using var fixture = new ExecutionFixture(client, tools: [tool]);
    var watched = new ConcurrentQueue<SessionChange>();
    var unwatched = new ConcurrentQueue<SessionChange>();
    using IDisposable watchedSubscription = await fixture.Session.SubscribeAsync(watched.Enqueue, watched: true);
    using IDisposable unwatchedSubscription = await fixture.Session.SubscribeAsync(unwatched.Enqueue, watched: false);
    Guid executionId = await fixture.StartExecutionAsync("start");

    try {
      await entered.Task.WaitAsync(TestTimeout);
      ToolProgressUpdate[] updates = watched.Select(change => change.ToolProgress).OfType<ToolProgressUpdate>().ToArray();
      Assert.Equal(2, updates.Length);
      Assert.Equal("partial", updates[0].Text);
      Assert.Contains("Earlier output omitted", updates[1].Text, StringComparison.Ordinal);
      Assert.InRange(Encoding.UTF8.GetByteCount(updates[1].Text!), 1, 50 * 1024);
      Assert.DoesNotContain(unwatched, change => change.ToolProgress is not null);
      Assert.Equal(watched.Where(change => change.ToolProgress is not null).Take(2).First().Version,
          watched.Where(change => change.ToolProgress is not null).Take(2).Last().Version);
    } finally {
      release.TrySetResult();
    }

    Assert.Equal(ExecutionOutcome.Completed,
        (await fixture.Session.WaitForExecutionFinishAsync(executionId).WaitAsync(TestTimeout)).Outcome);
    Assert.Null(watched.Last(change => change.ToolProgress is not null).ToolProgress!.Text);
  }

  [Fact]
  public async Task UnwatchedRegistrationRacingSettlementAndFenceMissesNoStatusAndGetsNoContentNotices() {
    var responseEntered = Signal();
    var responseRelease = Signal();
    var client = new ScriptedChatClient(token => Paused(responseEntered, responseRelease, token));
    await using var fixture = new ExecutionFixture(client);
    Guid executionId = await fixture.StartExecutionAsync("start");
    await responseEntered.Task.WaitAsync(TestTimeout);

    var settlementChanges = new ConcurrentQueue<SessionChange>();
    var settlementRace = Signal();
    var subscribing = Signal();
    var settling = Signal();
    Task<IDisposable> registrationTask = Task.Run(async () => {
      subscribing.TrySetResult();
      await settlementRace.Task;
      return await fixture.Session.SubscribeAsync(settlementChanges.Enqueue, watched: false);
    });
    Task releaseTask = Task.Run(async () => {
      settling.TrySetResult();
      await settlementRace.Task;
      responseRelease.TrySetResult();
    });
    await Task.WhenAll(subscribing.Task, settling.Task).WaitAsync(TestTimeout);
    settlementRace.TrySetResult();
    using IDisposable settlementRegistration = await registrationTask.WaitAsync(TestTimeout);
    await releaseTask.WaitAsync(TestTimeout);
    Assert.Equal(ExecutionOutcome.Completed,
        (await fixture.Session.WaitForExecutionFinishAsync(executionId).WaitAsync(TestTimeout)).Outcome);

    string[] settlementStatuses = StatusTransitions(settlementChanges);
    Assert.True(settlementStatuses.SequenceEqual(new[] { "idle" })
        || settlementStatuses.SequenceEqual(new[] { "running", "idle" }));
    Assert.All(settlementChanges, change => Assert.NotNull(change.Status));
    settlementRegistration.Dispose();

    var fenceChanges = new ConcurrentQueue<SessionChange>();
    var fenceRace = Signal();
    var fenceSubscribing = Signal();
    var fencing = Signal();
    Task<IDisposable> fenceRegistrationTask = Task.Run(async () => {
      fenceSubscribing.TrySetResult();
      await fenceRace.Task;
      return await fixture.Session.SubscribeAsync(fenceChanges.Enqueue, watched: false);
    });
    Task fenceTask = Task.Run(async () => {
      fencing.TrySetResult();
      await fenceRace.Task;
      await fixture.Session.StopAcceptingUserMessagesAsync();
    });
    await Task.WhenAll(fenceSubscribing.Task, fencing.Task).WaitAsync(TestTimeout);
    fenceRace.TrySetResult();
    using IDisposable fenceRegistration = await fenceRegistrationTask.WaitAsync(TestTimeout);
    await fenceTask.WaitAsync(TestTimeout);
    await fixture.Session.StopAcceptingUserMessagesAsync();

    string?[] fenceStatuses = fenceChanges.Select(change => change.Status).ToArray();
    Assert.True(fenceStatuses.SequenceEqual(new string?[] { "fenced" })
        || fenceStatuses.SequenceEqual(new string?[] { "idle", "fenced" }));
    Assert.All(fenceChanges, change => Assert.NotNull(change.Status));
    SessionSnapshot snapshot = await fixture.Session.ReadSnapshotAsync();
    Assert.True(snapshot.AdmissionFenced);
    Assert.False(snapshot.RequiresRecovery);
  }

  [Fact]
  public async Task FailedSettlementWriteAfterSubscriptionPublishesNeedsAttention() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    using var client = new ScriptedChatClient(Complete);
    var session = new PrimarySession(store.Sessions.CreatePrimary(Guid.NewGuid()), store, _ => client);
    var changes = new ConcurrentQueue<SessionChange>();
    using IDisposable subscription = await session.SubscribeAsync(changes.Enqueue, watched: true);
    database.Execute("""
      CREATE TRIGGER reject_settlement BEFORE UPDATE OF outcome ON execution_runs
      WHEN NEW.outcome IS NOT NULL
      BEGIN SELECT RAISE(ABORT, 'Injected settlement write failure'); END;
      """);

    UserMessageReceipt receipt = await session.SubmitUserMessageAsync(
        new(Guid.NewGuid(), 0, "hello", TestLlmSelection.Default));
    Guid executionId = Assert.IsType<Guid>(receipt.ExecutionId);
    Exception failure = await Assert.ThrowsAnyAsync<Exception>(
        () => session.WaitForExecutionFinishAsync(executionId).WaitAsync(TestTimeout));

    Assert.Equal(19, Assert.IsType<SqliteException>(failure.GetBaseException()).SqliteErrorCode);
    SessionSnapshot snapshot = await session.ReadSnapshotAsync();
    Assert.True(snapshot.AdmissionFenced);
    Assert.True(snapshot.RequiresRecovery);
    Assert.True(snapshot.StopRequested);
    Assert.Equal(executionId, snapshot.UnsettledExecutionId);
    Assert.Null(snapshot.LastSettlement);
    SessionChange[] notifications = changes.ToArray();
    Assert.Contains(notifications, change => change.Status == "needs-attention");
    SessionChange fault = notifications.Last(change => change.Status is not null);
    Assert.Equal("faulted-can-close", fault.Status);
    // A working-time hint can follow the fault without changing the structure watermark.
    Assert.Contains(notifications, change => change.Status is null && change.Version == fault.Version
        && change.StructureVersion == fault.Version);
    Assert.Equal(fault.Version, notifications[^1].StructureVersion);
  }

  [Fact]
  public async Task UnexpectedExecutionFailurePublishesNeedsAttention() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    using var client = new ScriptedChatClient(ScriptedResponses.Complete);
    database.Execute("""
      CREATE TRIGGER reject_output BEFORE INSERT ON execution_output
      BEGIN SELECT RAISE(ABORT, 'Injected output write failure'); END;
      """);
    var manager = new SessionManager(store, _ => client);
    PrimarySession session = await manager.CreatePrimaryAsync();
    var changes = new ConcurrentQueue<SessionChange>();
    using IDisposable subscription = await session.SubscribeAsync(changes.Enqueue, watched: false);
    UserMessageReceipt receipt = await session.SubmitUserMessageAsync(
        new(Guid.NewGuid(), 0, "hello", TestLlmSelection.Default));

    await Assert.ThrowsAnyAsync<Exception>(
        () => session.WaitForExecutionFinishAsync(receipt.ExecutionId!.Value).WaitAsync(TestTimeout));

    Assert.Equal("needs-attention", changes.Last().Status);
    SessionSnapshot snapshot = await session.ReadSnapshotAsync();
    Assert.True(snapshot.AdmissionFenced);
    Assert.False(snapshot.CanCloseAfterFailure);
    Assert.Equal(SessionCloseStatus.Busy, await manager.ClosePrimaryAsync(session.Id));
  }

  private static string[] StatusTransitions(IEnumerable<SessionChange> changes) {
    string[] statuses = changes.Select(change => change.Status).OfType<string>().ToArray();
    return statuses.Where((status, index) => index == 0 || status != statuses[index - 1]).ToArray();
  }
}
