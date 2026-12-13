using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.Providers;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.Tools;
using Xunit;
using static Urd.Backend.Tests.Support.ScriptedResponses;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Sessions;

// Public Stop acknowledges durable intent; the pause still joins all locally owned work.
public sealed class SessionStopTests {
  [Fact]
  public async Task AcknowledgesWhileCancellationCallbackAndLlmCleanupAreHeld() {
    var entered = Signal();
    var callbackEntered = Signal();
    var callbackRelease = Signal();
    var callbackExited = Signal();
    var cleanupEntered = Signal();
    var cleanupRelease = Signal();
    int callbacks = 0;
    async IAsyncEnumerable<ChatResponseUpdate> Response([EnumeratorCancellation] CancellationToken token) {
      // Deliberately retained until cancellation finishes; disposing this registration
      // in the iterator would couple the two independently held cleanup barriers.
      token.Register(() => {
        Interlocked.Increment(ref callbacks);
        callbackEntered.TrySetResult();
        callbackRelease.Task.WaitAsync(TestTimeout).GetAwaiter().GetResult();
        callbackExited.TrySetResult();
      });
      try {
        yield return Text("working");
        entered.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
      } finally {
        cleanupEntered.TrySetResult();
        await cleanupRelease.Task;
      }
    }

    var client = new ScriptedChatClient(Response);
    await using var fixture = new ExecutionFixture(client);
    Guid executionId = await fixture.StartExecutionAsync("start");
    Task<SessionExecutionResult> settlement = fixture.Session.WaitForExecutionFinishAsync(executionId);
    try {
      await entered.Task.WaitAsync(TestTimeout);
      StopReceipt interrupt = await fixture.Session.RequestStopAsync(executionId, StopAction.Interrupt)
          .WaitAsync(TestTimeout);
      Assert.Equal(executionId, interrupt.ExecutionId);
      Assert.Equal(StopStatus.Requested, interrupt.Status);
      Assert.Equal(StopAction.Interrupt, interrupt.Action);
      Assert.NotNull(interrupt.InterruptId);
      await Task.WhenAll(callbackEntered.Task, cleanupEntered.Task).WaitAsync(TestTimeout);
      Assert.Equal(interrupt, await fixture.Session.RequestStopAsync(executionId, StopAction.Interrupt)
          .WaitAsync(TestTimeout));
      Assert.Equal(1, Volatile.Read(ref callbacks));
      Assert.False(settlement.IsCompleted);
      Assert.Equal(new SessionPause(PauseReason.Interrupted, null, null, 1),
          Assert.Single((await fixture.Session.ReadSnapshotAsync()).Pauses!));
      Assert.Null(Assert.Single(StoredExecutions.Read(fixture.Database)).Outcome);
      SessionSnapshot snapshot = await fixture.Session.ReadSnapshotAsync();
      Assert.True(snapshot.StopRequested);
      Assert.Equal(executionId, snapshot.UnsettledExecutionId);
      Assert.Equal(interrupt.InterruptId, snapshot.InterruptId);
      Assert.Null(snapshot.LastSettlement);
      UserMessageReceipt refused = await fixture.Session.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, "too soon", TestLlmSelection.Default));
      Assert.Equal(MessageRefusalReason.Stopping, refused.RefusalReason);

      callbackRelease.TrySetResult();
      await callbackExited.Task.WaitAsync(TestTimeout);
      Assert.False(settlement.IsCompleted); // Llm cleanup still owns the run.
      Assert.Equal(1, client.Calls);
    } finally {
      callbackRelease.TrySetResult();
      cleanupRelease.TrySetResult();
    }

    SessionSnapshot paused = await WaitForPauseAsync(fixture.Session, executionId, settlement);
    var workingTime = Assert.IsType<SessionWorkingTime>(paused.WorkingTime);
    Assert.Null(workingTime.StartedAt);
    Assert.False(workingTime.HasUnknownDuration);
    Assert.Equal(StopStatus.Requested, (await fixture.Session.RequestStopAsync(executionId)).Status);
    var afterStop = Assert.IsType<SessionWorkingTime>((await fixture.Session.ReadSnapshotAsync()).WorkingTime);
    Assert.Equal(workingTime with { Breakdown = null }, afterStop with { Breakdown = null });
    Assert.Equal(workingTime.Breakdown?.Active, afterStop.Breakdown?.Active);
    Assert.Equal<SessionWorkingTimeBucket>(workingTime.Breakdown?.Completed ?? [], afterStop.Breakdown?.Completed ?? []);
    Assert.Equal(new StopReceipt(executionId, StopStatus.Settled, ExecutionOutcome.Cancelled),
        await fixture.Session.RequestStopAsync(executionId).WaitAsync(TestTimeout));
  }

  [Fact]
  public async Task NoncooperatingParallelToolsDrainAndAreNotReplayedOnContinue() {
    var entered = Signal();
    var release = Signal();
    var cancellationObserved = Signal();
    int effects = 0;
    async Task<int> Step(int number, CancellationToken token) {
      using CancellationTokenRegistration registration = token.Register(() => cancellationObserved.TrySetResult());
      if (Interlocked.Increment(ref effects) == 2)
        entered.TrySetResult();
      await release.Task; // Deliberately ignores cancellation; Stop cannot forcibly kill a function.
      return number;
    }

    AIFunction step = AIFunctionFactory.Create(Step, name: "step");
    int requests = 0;
    var client = new ScriptedChatClient(token => Interlocked.Increment(ref requests) == 1 ? ToolBatch(token,
        new("first", "step", new Dictionary<string, object?> { ["number"] = 1 }),
        new("second", "step", new Dictionary<string, object?> { ["number"] = 2 })) : Complete(token));
    await using var fixture = new ExecutionFixture(client, [step]);
    Guid executionId = await fixture.StartExecutionAsync("start");
    Task<SessionExecutionResult> settlement = fixture.Session.WaitForExecutionFinishAsync(executionId);
    var submission = new UserMessageSubmission(Guid.NewGuid(), 0, "pending steering", TestLlmSelection.Default);
    var continuation = new ContinuationSubmission(Guid.NewGuid(), 0, executionId, TestLlmSelection.Default, ResumePaused: true);
    UserMessageReceipt? accepted = null;
    try {
      await entered.Task.WaitAsync(TestTimeout);
      accepted = await fixture.Session.SubmitUserMessageAsync(submission);
      Assert.Equal(MessageAcceptance.Accepted, accepted.Acceptance);
      Assert.Equal(executionId, accepted.ExecutionId);
      SessionSnapshot pendingSnapshot = await fixture.Session.ReadSnapshotAsync();
      Assert.Contains(pendingSnapshot.PendingInputs, input => input.SubmissionId == submission.SubmissionId);
      Assert.Equal(StopStatus.Requested,
          (await fixture.Session.RequestStopAsync(executionId).WaitAsync(TestTimeout)).Status);
      await cancellationObserved.Task.WaitAsync(TestTimeout);
      SessionSnapshot snapshot = await fixture.Session.ReadSnapshotAsync();
      Assert.True(snapshot.StopRequested);
      Assert.Equal(executionId, snapshot.UnsettledExecutionId);
      Assert.Null(snapshot.LastSettlement);
      Assert.False(settlement.IsCompleted);
      Assert.Equal(submission.SubmissionId, Assert.Single(snapshot.PendingInputs).SubmissionId);
      Assert.Null(Assert.Single(StoredExecutions.Read(fixture.Database)).Outcome);
      TranscriptHistoryPage history = await fixture.Session.Transcript.ReadHistoryAsync(
          new(TranscriptHistoryMode.Latest, snapshot.HistoryRevision));
      Assert.DoesNotContain(history.Entries, entry => entry.Entry.EntryId == submission.SubmissionId);
      Assert.Empty(history.Settlements); // The run is not settled yet.
      StoredDelivery retired = Assert.Single(StoredDeliveries.Read(fixture.Database), row => row.SubmissionId == submission.SubmissionId);
      Assert.Null(retired.RequestId);
      Assert.Null(retired.Outcome); // Interrupt preserves pending steering.
      Assert.Equal(accepted, await fixture.Session.SubmitUserMessageAsync(submission));
      Assert.Equal(2, Volatile.Read(ref effects));
      Assert.Equal(1, client.Calls);
      Assert.All(StoredTools.Read(fixture.Database), tool => {
        Assert.True(tool.Started);
        Assert.Null(tool.ResultJson);
      });
      UserMessageReceipt refused = await fixture.Session.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, "replacement", TestLlmSelection.Default));
      Assert.Equal(MessageRefusalReason.Stopping, refused.RefusalReason);
      Assert.Null(await fixture.Session.ContinueAsync(continuation));
    } finally {
      release.TrySetResult();
    }

    SessionSnapshot paused = await WaitForPauseAsync(fixture.Session, executionId, settlement);
    Assert.True(paused.CanContinue);
    Assert.Equal(submission.SubmissionId, Assert.Single(paused.PendingInputs).SubmissionId);
    Assert.Equal(2, Volatile.Read(ref effects));
    Assert.Equal(1, client.Calls);
    Assert.All(StoredTools.Read(fixture.Database), tool => {
      Assert.True(tool.Started);
      Assert.Equal(ExecutionOutcome.Failed, tool.Outcome);
      Assert.Equal("interrupted; may or may not have run", tool.Error);
      Assert.NotNull(tool.ResultJson);
    });
    Assert.Equal(accepted, await fixture.Session.ReadUserMessageReceiptAsync(submission.SubmissionId));

    Assert.Equal(executionId, Assert.IsType<ContinuationReceipt>(await fixture.Session.ContinueAsync(
        continuation with { ExpectedInterruptId = paused.InterruptId })).ExecutionId);
    await AssertExecutionOutcomeAsync(fixture.Session, executionId, ExecutionOutcome.Completed);
    Assert.Equal(2, Volatile.Read(ref effects));
    Assert.Equal(2, client.Calls);
    Assert.Contains(client.LastRequest, message => message.Text == submission.Text);
    FunctionResultContent[] results = client.LastRequest.SelectMany(message => message.Contents)
        .OfType<FunctionResultContent>().ToArray();
    Assert.Equal(new[] { "first", "second" }, results.Select(result => result.CallId));
    Assert.All(results, result => Assert.Contains("interrupted; may or may not have run", result.Result!.ToString(),
        StringComparison.Ordinal));
  }

  [Fact]
  public async Task ReinterruptSupersedesOnlyTheAddressedPendingResume() {
    var entered = Signal();
    var releaseProvider = Signal();
    var joining = Signal();
    var releaseCleanup = Signal();
    int requests = 0;
    var client = new ScriptedChatClient(token => Interlocked.Increment(ref requests) == 1
        ? Paused(entered, releaseProvider, token, joining, releaseCleanup) : Complete(token));
    await using var fixture = new ExecutionFixture(client);
    PrimarySession session = fixture.Session;
    Guid run = await fixture.StartExecutionAsync("Interrupt and change my mind");
    Task<SessionExecutionResult> draining = session.WaitForExecutionFinishAsync(run);
    try {
      await entered.Task.WaitAsync(TestTimeout);
      StopReceipt first = await session.RequestStopAsync(run, StopAction.Interrupt);
      Assert.Equal(StopStatus.Requested, first.Status);
      await joining.Task.WaitAsync(TestTimeout);
      var resume = new ContinuationSubmission(Guid.NewGuid(), 0, run, TestLlmSelection.Default,
          ResumePaused: true, ExpectedInterruptId: first.InterruptId);
      var tooEarly = new SessionOperation(SessionOperationKind.Continuation, Guid.NewGuid());
      Assert.Equal(OperationInterruptStatus.Prevented, (await session.InterruptOperationAsync(tooEarly)).Status);
      Assert.Null(await session.ContinueAsync(resume with { OperationId = tooEarly.Id }));
      Assert.Equal(first.InterruptId, (await session.ReadSnapshotAsync()).InterruptId);
      ContinuationReceipt accepted = Assert.IsType<ContinuationReceipt>(await session.ContinueAsync(resume));

      // Delayed Stop for the initial owner cannot undo the accepted Resume.
      Assert.Equal(StopStatus.Stale, (await session.RequestStopAsync(run, StopAction.Interrupt)).Status);
      var operation = new SessionOperation(SessionOperationKind.Continuation, resume.OperationId);
      OperationInterruptReceipt second = await session.InterruptOperationAsync(operation);
      Assert.Equal(OperationInterruptStatus.Requested, second.Status);
      Assert.Equal(run, second.ExecutionId);
      Assert.Equal(second, await session.InterruptOperationAsync(operation));
      Assert.NotNull(second.InterruptId);
      Assert.NotEqual(first.InterruptId, second.InterruptId);
      Assert.Equal(accepted, await session.ContinueAsync(resume));
      Assert.Null(await session.ContinueAsync(resume with { OperationId = Guid.NewGuid() }));
      SessionSnapshot stoppedAgain = await session.ReadSnapshotAsync();
      Assert.True(stoppedAgain.CanContinue);
      Assert.Null(stoppedAgain.PendingResumeOperationId);
      Assert.Equal(second.InterruptId, stoppedAgain.InterruptId);

      releaseCleanup.TrySetResult();
      await WaitForPauseAsync(session, run, draining);
      Assert.Equal(1, client.Calls);
      Assert.Equal(accepted, await session.ReadContinuationReceiptAsync(resume.OperationId));
      ContinuationSubmission next = resume with { OperationId = Guid.NewGuid(), ExpectedInterruptId = second.InterruptId };
      Assert.Equal(run, (await session.ContinueAsync(next))?.ExecutionId);
      await AssertExecutionOutcomeAsync(session, run, ExecutionOutcome.Completed);
      Assert.Equal(2, client.Calls);
    } finally {
      releaseProvider.TrySetResult();
      releaseCleanup.TrySetResult();
    }
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task ResumeHandoffProjectionFailureFencesTheReplacementWithoutLeavingItsStartGateParked(bool pendingDuringDrain) {
    var entered = Signal();
    var joining = Signal();
    var releaseProvider = Signal();
    var releaseCleanup = Signal();
    int requests = 0;
    var client = new ScriptedChatClient(token => Interlocked.Increment(ref requests) == 1
        ? Paused(entered, releaseProvider, token, joining, releaseCleanup) : Complete(token));
    await using var fixture = new ExecutionFixture(client) { ExpectFencedExecution = true };
    PrimarySession session = fixture.Session;
    Guid run = await fixture.StartExecutionAsync("interrupt before the projection fault");
    Task<SessionExecutionResult> draining = session.WaitForExecutionFinishAsync(run);
    try {
      await entered.Task.WaitAsync(TestTimeout);
      StopReceipt stop = await session.RequestStopAsync(run, StopAction.Interrupt);
      await joining.Task.WaitAsync(TestTimeout);
      var resume = new ContinuationSubmission(Guid.NewGuid(), 0, run, TestLlmSelection.Default,
          ResumePaused: true, ExpectedInterruptId: stop.InterruptId);
      ContinuationReceipt? receipt = null;
      if (pendingDuringDrain)
        receipt = Assert.IsType<ContinuationReceipt>(await session.ContinueAsync(resume));
      else {
        releaseCleanup.TrySetResult();
        await WaitForPauseAsync(session, run, draining);
      }
      if (pendingDuringDrain) {
        fixture.Database.Execute("""
            CREATE TRIGGER fail_resume_projection AFTER DELETE ON execution_pauses
            WHEN OLD.resume_operation_id IS NOT NULL
            BEGIN
              UPDATE execution_runs SET working_started_at = 'invalid timestamp' WHERE run_id = OLD.run_id;
            END;
            """); // raw-sql: induce a snapshot fault after pending Resume commits
      } else {
        fixture.Database.Execute("""
            CREATE TRIGGER fail_resume_projection AFTER DELETE ON execution_pauses
            BEGIN
              INSERT INTO execution_pauses (pause_id, primary_session_id, run_id, reason, provider_id, provider_name, purpose)
              VALUES ('projection-fault', OLD.primary_session_id, OLD.run_id, 1, 'invalid guid', 'fixture', 'fixture');
            END;
            """); // raw-sql: induce a pause projection fault after direct Resume commits
      }

      if (pendingDuringDrain) {
        releaseCleanup.TrySetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => draining.WaitAsync(TestTimeout));
      } else {
        await Assert.ThrowsAsync<FormatException>(() => session.ContinueAsync(resume));
      }
      await Assert.ThrowsAsync<FormatException>(() => session.WaitForExecutionFinishAsync(run).WaitAsync(TestTimeout));
      Assert.Equal(1, client.Calls);
      ContinuationReceipt stored = Assert.IsType<ContinuationReceipt>(await session.ReadContinuationReceiptAsync(resume.OperationId));
      Assert.Equal(resume.OperationId, stored.OperationId);
      Assert.Equal(run, stored.ExecutionId);
      if (pendingDuringDrain)
        Assert.Equal(receipt, stored);
    } finally {
      releaseProvider.TrySetResult();
      releaseCleanup.TrySetResult();
      fixture.Database.Execute("DROP TRIGGER IF EXISTS fail_resume_projection; DELETE FROM execution_pauses WHERE pause_id = 'projection-fault'; UPDATE execution_runs SET working_started_at = NULL WHERE working_started_at = 'invalid timestamp';");
    }
  }

  [Fact]
  public async Task ADelayedResumeCannotContinueSettledHistoryAfterTerminalStop() {
    var entered = Signal();
    var release = Signal();
    int calls = 0;
    var client = new ScriptedChatClient(token => Interlocked.Increment(ref calls) == 1
        ? Paused(entered, release, token) : Complete(token));
    await using var fixture = new ExecutionFixture(client);
    PrimarySession session = fixture.Session;
    Guid run = await fixture.StartExecutionAsync("interrupted prompt");
    await entered.Task.WaitAsync(TestTimeout);
    Assert.Equal(StopStatus.Requested, (await session.RequestStopAsync(run)).Status);
    SessionSnapshot paused = await WaitForPauseAsync(session, run);
    Assert.True(paused.CanContinue);
    var delayed = new ContinuationSubmission(Guid.NewGuid(), paused.HistoryRevision, run,
        TestLlmSelection.Default, ResumePaused: true, ExpectedInterruptId: paused.InterruptId);
    Assert.Null(await session.ContinueAsync(delayed with { ResumePaused = false, ExpectedInterruptId = null }));
    Assert.Equal(StopStatus.Requested, (await session.RequestStopAsync(run)).Status);
    SessionSnapshot settled = await session.ReadSnapshotAsync();
    Assert.True(settled.CanContinue); // Same tail and revision, but it's no longer resumable.
    Assert.Equal(paused.HistoryRevision, settled.HistoryRevision);
    Assert.Equal(run, settled.LastSettlement?.ExecutionId);

    Assert.Null(await session.ContinueAsync(delayed));
    Assert.Null(await session.ReadContinuationReceiptAsync(delayed.OperationId));
    Assert.Equal(1, client.Calls);

    var fresh = delayed with { OperationId = Guid.NewGuid(), ResumePaused = false, ExpectedInterruptId = null };
    Assert.Equal(fresh.OperationId, Assert.IsType<ContinuationReceipt>(await session.ContinueAsync(fresh)).ExecutionId);
    await AssertExecutionOutcomeAsync(session, fresh.OperationId, ExecutionOutcome.Completed);
  }

  [Fact]
  public async Task EndCanSettleAnUnownedProviderPauseWithoutSending() {
    using var database = new TemporaryDatabase();
    Guid sessionId = Guid.NewGuid(), run = Guid.NewGuid();
    LlmSelection selection = TestLlmSelection.Default;
    using (UrdStore store = TestStore.Open(database)) {
      store.Sessions.CreatePrimary(sessionId);
      Assert.True(store.UserMessages.Submit(sessionId, 0, new(Guid.NewGuid(), 0, "paused", selection),
          accepting: true, run).NewlyAccepted);
      // Persist the evidence a quota wait leaves after a crash, without an execution owner.
      var cause = new PauseCause(PauseReason.Quota, selection.Connection.Id, "fixture", () => true);
      store.Pauses.Register(new(sessionId, run, 0), cause, "main");
    }
    using var reopened = UrdStore.Open(database.Path);
    reopened.RecoverInterruptedExecutions();
    using var client = new ScriptedChatClient(Complete);
    await using var manager = new SessionManager(reopened, _ => client);
    PrimarySession session = await manager.GetPrimaryAsync(sessionId);
    SessionSnapshot paused = await session.ReadSnapshotAsync();
    Assert.Equal(run, paused.UnsettledExecutionId);
    Assert.Equal(PauseReason.Quota, Assert.Single(paused.Pauses!).Reason);
    Assert.Null(paused.InterruptId);
    Assert.Equal(StopAction.EndPaused, paused.StopAction);
    Assert.Equal(StopStatus.Stale, (await session.RequestStopAsync(run, StopAction.Interrupt)).Status);
    Assert.Equal(StopStatus.NotFound, (await session.RequestStopAsync(Guid.NewGuid(), StopAction.EndPaused)).Status);
    Assert.Equal(new StopReceipt(run, StopStatus.Requested, Action: StopAction.EndPaused),
        await session.RequestStopAsync(run, StopAction.EndPaused));
    Assert.Equal(new SessionExecutionResult(run, ExecutionOutcome.Cancelled), await session.WaitForExecutionFinishAsync(run));
    Assert.Null((await session.ReadSnapshotAsync()).StopAction);
    Assert.Equal(0, client.Calls);
  }

  [Fact]
  public async Task RetainedSendAndContinueReceiptsDoNotResumeASecondPause() {
    var firstRequest = Signal();
    var secondRequest = Signal();
    var remainPending = Signal();
    int calls = 0;
    var client = new ScriptedChatClient(token => Paused(
        Interlocked.Increment(ref calls) == 1 ? firstRequest : secondRequest, remainPending, token));
    await using var fixture = new ExecutionFixture(client);
    var session = fixture.Session;
    var send = new UserMessageSubmission(Guid.NewGuid(), 0, "pause twice", TestLlmSelection.Default);
    UserMessageReceipt original = await session.SubmitUserMessageAsync(send);
    Guid run = Assert.IsType<Guid>(original.ExecutionId);
    await firstRequest.Task.WaitAsync(TestTimeout);
    Assert.Equal(StopStatus.Requested, (await session.RequestStopAsync(run)).Status);
    SessionSnapshot firstPause = await WaitForPauseAsync(session, run);
    Assert.Equal(StopStatus.Stale, (await session.RequestStopAsync(run, StopAction.Interrupt)).Status);

    var resume = new ContinuationSubmission(Guid.NewGuid(), 0, run, TestLlmSelection.Default,
        ResumePaused: true, ExpectedInterruptId: firstPause.InterruptId);
    Assert.Null(await session.ContinueAsync(resume with { ExpectedInterruptId = null }));
    ContinuationReceipt continued = Assert.IsType<ContinuationReceipt>(await session.ContinueAsync(resume));
    Assert.Equal(run, continued.ExecutionId);
    await secondRequest.Task.WaitAsync(TestTimeout);
    // Delayed Stop paused run from the first pause must not interrupt the resumed run.
    Assert.Equal(StopStatus.Stale, (await session.RequestStopAsync(run, StopAction.EndPaused)).Status);
    Assert.Equal(StopStatus.Stale, (await session.RequestStopAsync(run, StopAction.Interrupt)).Status);
    Assert.Equal(StopStatus.Stale, (await session.RequestStopAsync(run, StopAction.Interrupt, Guid.NewGuid())).Status);
    SessionSnapshot running = await session.ReadSnapshotAsync();
    Assert.False(running.StopRequested);
    Assert.Equal(resume.OperationId, running.ActiveResumeOperationId);
    StopReceipt secondStop = await session.RequestStopAsync(run, StopAction.Interrupt, resume.OperationId);
    Assert.Equal(StopAction.Interrupt, secondStop.Action);
    SessionSnapshot secondPause = await WaitForPauseAsync(session, run);
    Assert.NotNull(secondStop.InterruptId);
    Assert.Equal(secondStop.InterruptId, secondPause.InterruptId);
    Assert.NotEqual(firstPause.InterruptId, secondPause.InterruptId);

    Assert.Equal(original, await session.SubmitUserMessageAsync(send));
    Assert.Equal(continued, await session.ContinueAsync(resume));
    await Assert.ThrowsAsync<UserMessageConflictException>(() => session.ContinueAsync(resume with { ResumePaused = false }));
    Assert.Equal(original, await session.ReadUserMessageReceiptAsync(send.SubmissionId));
    Assert.Equal(continued, await session.ReadContinuationReceiptAsync(resume.OperationId));
    SessionSnapshot stillPaused = await session.ReadSnapshotAsync();
    Assert.True(stillPaused.CanContinue);
    Assert.Equal(run, stillPaused.UnsettledExecutionId);
    Assert.Equal(PauseReason.Interrupted, Assert.Single(stillPaused.Pauses!).Reason);
    Assert.Equal(2, client.Calls);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task StopSaveFailureStillCancelsLocallyAndBlocksLateOutputSuccessAndPendingWork(bool finalOutput) {
    var entered = Signal();
    var release = Signal();
    var cancelled = Signal();
    var cleanupEntered = Signal();
    var cleanupRelease = Signal();
    async IAsyncEnumerable<ChatResponseUpdate> UncooperativeResponse([EnumeratorCancellation] CancellationToken token) {
      using CancellationTokenRegistration registration = token.Register(() => cancelled.TrySetResult());
      yield return Text(new string('x', 16 * 1024));
      entered.TrySetResult();
      await release.Task; // The provider deliberately tries to return output after local cancellation.
      yield return Text(new string('y', 16 * 1024));
      yield return new() { FinishReason = ChatFinishReason.Stop };
    }

    var client = new ScriptedChatClient(token => finalOutput
        ? new HeldDisposal(Complete(token), cleanupEntered, cleanupRelease.Task)
        : UncooperativeResponse(token));
    await using var fixture = new ExecutionFixture(client);
    Guid executionId = await fixture.StartExecutionAsync("start");
    var recorder = fixture.Session.Recorder;
    Task<SessionExecutionResult> settlement = fixture.Session.WaitForExecutionFinishAsync(executionId);
    var submission = new UserMessageSubmission(Guid.NewGuid(), 0, "pending steering", TestLlmSelection.Default);
    UserMessageReceipt? accepted = null;
    try {
      await (finalOutput ? cleanupEntered.Task : entered.Task).WaitAsync(TestTimeout);
      accepted = await fixture.Session.SubmitUserMessageAsync(submission);
      Assert.Equal(MessageAcceptance.Accepted, accepted.Acceptance);
      StoredRequest request = Assert.Single(StoredExecutions.ReadRequests(fixture.Database));
      var lastChunk = StoredLlmResponses.Read(fixture.Database)[^1];
      Assert.Equal(finalOutput, lastChunk.Final);
      string outputBeforeStop = StoredLlmResponses.ReadText(fixture.Database);
      fixture.Database.Execute("""
        CREATE TRIGGER reject_stop BEFORE INSERT ON execution_pauses
        BEGIN SELECT RAISE(ABORT, 'Injected Stop failure'); END;
        """);

      SqliteException failure = await Assert.ThrowsAsync<SqliteException>(
          () => fixture.Session.RequestStopAsync(executionId).WaitAsync(TestTimeout));
      Assert.Equal(19, failure.SqliteErrorCode);
      if (!finalOutput)
        await cancelled.Task.WaitAsync(TestTimeout);
      StoredExecution saved = Assert.Single(StoredExecutions.Read(fixture.Database));
      Assert.False(saved.Stopping); // The rejected transaction did not acknowledge durable intent.
      Assert.Null(saved.Outcome);
      SessionSnapshot snapshot = await fixture.Session.ReadSnapshotAsync();
      Assert.True(snapshot.AdmissionFenced);
      Assert.True(snapshot.StopRequested); // Local intent must not be hidden by the failed write.
      Assert.Equal(executionId, snapshot.UnsettledExecutionId);
      Assert.Null(snapshot.LastSettlement);
      Assert.Contains(snapshot.PendingInputs, input => input.SubmissionId == submission.SubmissionId);
      Assert.False(settlement.IsCompleted);
      UserMessageReceipt refused = await fixture.Session.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, "new work", TestLlmSelection.Default));
      Assert.Equal(MessageAcceptance.Refused, refused.Acceptance);
      Assert.Equal(MessageRefusalReason.Stopping, refused.RefusalReason);
      Assert.Equal(accepted, await fixture.Session.SubmitUserMessageAsync(submission));
      StoredDelivery pending = Assert.Single(StoredDeliveries.Read(fixture.Database), row => row.SubmissionId == submission.SubmissionId);
      Assert.Null(pending.RequestId);
      Assert.Null(pending.Outcome); // Retirement rolled back too; local cancellation must still prevent a claim.

      // Each probe is otherwise valid in storage, so rejection exercises the local Stop guard.
      if (finalOutput) {
        Assert.False(await recorder.CompleteRequestAsync(
            new(request.RequestId, ExecutionOutcome.Completed)));
      } else {
        Assert.False(await recorder.RecordOutputAsync(
            new(request.RequestId, lastChunk.ResponseId, lastChunk.ChunkIndex + 1, "late output", true)));
      }
      Assert.Equal(outputBeforeStop, StoredLlmResponses.ReadText(fixture.Database));
      Assert.Null(Assert.Single(StoredExecutions.ReadRequests(fixture.Database)).Outcome);
    } finally {
      release.TrySetResult();
      cleanupRelease.TrySetResult();
      fixture.Database.Execute("DROP TRIGGER IF EXISTS reject_stop;");
      await settlement.WaitAsync(TestTimeout);
    }

    Assert.Equal(ExecutionOutcome.Cancelled, (await settlement).Outcome);
    Assert.Equal(ExecutionOutcome.Cancelled, Assert.Single(StoredExecutions.ReadRequests(fixture.Database)).Outcome);
    Assert.False(Assert.Single(StoredExecutions.Read(fixture.Database)).Stopping);
    Assert.True((await fixture.Session.ReadSnapshotAsync()).AdmissionFenced);
    Assert.Equal(finalOutput ? "done" : new string('x', 16 * 1024), StoredLlmResponses.ReadText(fixture.Database));
    Assert.Equal(finalOutput, StoredLlmResponses.Read(fixture.Database)[^1].Final);
    Assert.Equal(1, client.Calls);
    Assert.Equal(accepted, await fixture.Session.ReadUserMessageReceiptAsync(submission.SubmissionId));
    SessionSnapshot settled = await fixture.Session.ReadSnapshotAsync();
    Assert.Equal(ExecutionOutcome.Cancelled, settled.LastSettlement!.Outcome);
    Assert.Empty(settled.PendingInputs);
    TranscriptHistoryPage history = await fixture.Session.Transcript.ReadHistoryAsync(
        new(TranscriptHistoryMode.Latest, settled.HistoryRevision));
    Assert.DoesNotContain(history.Entries, entry => entry.Entry.EntryId == submission.SubmissionId);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task RetainedRecorderCannotWakeOrStopTheResumedDriver(bool fatal) {
    var entered = Signal();
    var release = Signal();
    var waiting = Signal();
    var tool = new TestAgentTool("work", async (_, _, token) => {
      await release.Task.WaitAsync(token);
      return new ToolOutput("done", []);
    });
    int calls = 0;
    var client = new ScriptedChatClient(token => Interlocked.Increment(ref calls) switch {
      1 => Paused(entered, release, token),
      2 => ToolBatch(token, new FunctionCallContent("late", "work", new Dictionary<string, object?> { ["background"] = true })),
      _ => Complete(token)
    });
    await using var fixture = new ExecutionFixture(client, [tool]);
    PrimarySession session = fixture.Session;
    using IDisposable subscription = await session.SubscribeAsync(change => {
      if (change.Status == "waiting")
        waiting.TrySetResult();
    }, watched: true);
    Guid run = await fixture.StartExecutionAsync("original");
    try {
      await entered.Task.WaitAsync(TestTimeout);
      var retained = session.Recorder;
      await session.RequestStopAsync(run);
      SessionSnapshot paused = await WaitForPauseAsync(session, run);
      Assert.Equal(run, (await session.ContinueAsync(new(Guid.NewGuid(), 0, run, TestLlmSelection.Default,
          ResumePaused: true, ExpectedInterruptId: paused.InterruptId)))?.ExecutionId);
      await waiting.Task.WaitAsync(TestTimeout);
      Assert.Equal(retained.Identity, session.Recorder.Identity);
      Assert.NotSame(retained, session.Recorder);
      Task notification;
      Task<bool> stillParked;
      using (await session.LockAsync()) {
        // Queue the observation immediately after the notification, before a woken driver can park again.
        notification = fatal
            ? retained.ReportAuxiliaryFailureAsync(new InvalidOperationException("late failure"))
            : retained.RecheckReadinessAsync();
        stillParked = session.ReadUnderLockAsync(() => session.CurrentExecution!.IsParkedOnBackgroundTools);
      }
      await notification;
      Assert.True(await stillParked);
      Assert.False((await session.ReadSnapshotAsync()).RequiresRecovery);
    } finally {
      release.TrySetResult();
    }
    await AssertExecutionOutcomeAsync(session, run, ExecutionOutcome.Completed);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task RetainedRecorderCannotWriteIntoAReplacementExecution(bool resume) {
    var originalEntered = Signal();
    var originalRelease = Signal();
    var replacementEntered = Signal();
    var replacementRelease = Signal();
    int calls = 0;
    var client = new ScriptedChatClient(token => Interlocked.Increment(ref calls) == 1
        ? Paused(originalEntered, originalRelease, token)
        : Paused(replacementEntered, replacementRelease, token));
    await using var fixture = new ExecutionFixture(client);

    Guid original = await fixture.StartExecutionAsync("original");
    await originalEntered.Task.WaitAsync(TestTimeout);
    var originalRecorder = fixture.Session.Recorder;
    Assert.Equal(original, originalRecorder.Identity.ExecutionId);
    Assert.Equal(0L, originalRecorder.Identity.HistoryRevision);

    Assert.Equal(StopStatus.Requested,
        (await fixture.Session.RequestStopAsync(original).WaitAsync(TestTimeout)).Status);
    Guid replacement;
    if (resume) {
      SessionSnapshot paused = await WaitForPauseAsync(fixture.Session, original);
      Assert.Equal(original, (await fixture.Session.ContinueAsync(new(Guid.NewGuid(), 0, original, TestLlmSelection.Default,
          ResumePaused: true, ExpectedInterruptId: paused.InterruptId)))?.ExecutionId);
      replacement = original;
    } else {
      await EndInterruptedExecutionAsync(fixture.Session, original);
      replacement = await fixture.StartExecutionAsync("replacement");
      Assert.NotEqual(original, replacement);
    }
    await replacementEntered.Task.WaitAsync(TestTimeout);
    var replacementRecorder = fixture.Session.Recorder;
    Assert.Equal(replacement, replacementRecorder.Identity.ExecutionId);
    Assert.Equal(originalRecorder.Identity.HistoryRevision, replacementRecorder.Identity.HistoryRevision);
    Assert.NotSame(originalRecorder, replacementRecorder);
    StoredRequest request = Assert.Single(StoredExecutions.ReadRequests(fixture.Database),
        row => row.ExecutionId == replacement && row.Outcome is null);
    // Both writes would be valid for the replacement recorder, even before buffered text flushes.
    Assert.False(await originalRecorder.RecordToolCallAsync(request.RequestId, "stale-call", "lookup"));
    Assert.False(await originalRecorder.CompleteRequestAsync(
        new(request.RequestId, ExecutionOutcome.Failed, "stale failure")));
    Assert.Null(Assert.Single(StoredExecutions.ReadRequests(fixture.Database), row => row.RequestId == request.RequestId).Outcome);
    var history = await fixture.Session.Transcript.ReadHistoryAsync(new(TranscriptHistoryMode.Latest, 0));
    Assert.DoesNotContain(history.Entries, entry => entry.Tool?.CallId == "stale-call");

    originalRelease.TrySetResult();
    replacementRelease.TrySetResult();
  }

  [Fact]
  public async Task StopAcknowledgesAnIndependentChatWhileAnotherStopWaitsForItsGuard() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    var firstEntered = Signal();
    var secondEntered = Signal();
    var releaseProvider = Signal();
    int requests = 0;
    using var client = new ScriptedChatClient(token => Paused(
        Interlocked.Increment(ref requests) == 1 ? firstEntered : secondEntered, releaseProvider, token));
    var manager = new SessionManager(store, _ => client);
    PrimarySession first = await manager.CreatePrimaryAsync();
    PrimarySession second = await manager.CreatePrimaryAsync();
    Task<StopReceipt>? firstStop = null;
    Task<StopReceipt>? secondStop = null;
    try {
      Guid firstRun = await StartAsync(first);
      await firstEntered.Task.WaitAsync(TestTimeout);
      Guid secondRun = await StartAsync(second);
      await secondEntered.Task.WaitAsync(TestTimeout);

      using (await first.LockAsync()) {
        // Start the Stop inline so it reaches the held guard before we address the other chat.
        firstStop = first.RequestStopAsync(firstRun, StopAction.Interrupt);
        Assert.False(firstStop.IsCompleted);
        secondStop = second.RequestStopAsync(secondRun, StopAction.Interrupt);
        AssertRequested(await secondStop.WaitAsync(TestTimeout), secondRun);
        Assert.False(firstStop.IsCompleted);
      }

      AssertRequested(await firstStop.WaitAsync(TestTimeout), firstRun);
    } finally {
      releaseProvider.TrySetResult();
      try {
        await Task.WhenAll(firstStop ?? Task.CompletedTask, secondStop ?? Task.CompletedTask).WaitAsync(TestTimeout);
      } finally {
        await manager.ShutdownSessionsAsync().WaitAsync(TestTimeout);
      }
    }

    static async Task<Guid> StartAsync(PrimarySession session) {
      UserMessageReceipt receipt = await session.SubmitUserMessageAsync(
          new(Guid.NewGuid(), 0, "held conversation", TestLlmSelection.Default));
      return Assert.IsType<Guid>(receipt.ExecutionId);
    }

    static void AssertRequested(StopReceipt receipt, Guid run) {
      Assert.Equal(run, receipt.ExecutionId);
      Assert.Equal(StopStatus.Requested, receipt.Status);
      Assert.Equal(StopAction.Interrupt, receipt.Action);
      Assert.NotNull(receipt.InterruptId);
    }
  }

  [Fact]
  public async Task StaleWrongSessionAndMissingStopsLeaveReplacementAndIndependentSessionUntouched() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    var independentEntered = Signal();
    var independentRelease = Signal();
    var replacementEntered = Signal();
    var replacementRelease = Signal();
    CancellationToken independentToken = default;
    CancellationToken replacementToken = default;
    int request = 0;
    using var client = new ScriptedChatClient(token => Interlocked.Increment(ref request) switch {
      1 => Complete(token),
      2 => Independent(token),
      _ => Replacement(token)
    });
    IAsyncEnumerable<ChatResponseUpdate> Independent(CancellationToken token) {
      independentToken = token;
      return Paused(independentEntered, independentRelease, token);
    }
    IAsyncEnumerable<ChatResponseUpdate> Replacement(CancellationToken token) {
      replacementToken = token;
      return Paused(replacementEntered, replacementRelease, token);
    }

    var manager = new SessionManager(store, _ => client);
    PrimarySession target = await manager.CreatePrimaryAsync();
    PrimarySession independent = await manager.CreatePrimaryAsync();
    try {
      Guid original = await StartAsync(target, "original");
      await target.WaitForExecutionFinishAsync(original).WaitAsync(TestTimeout);
      Guid independentExecution = await StartAsync(independent, "independent");
      await independentEntered.Task.WaitAsync(TestTimeout);
      Guid replacement = await StartAsync(target, "replacement");
      await replacementEntered.Task.WaitAsync(TestTimeout);
      Task<SessionExecutionResult> independentSettlement = independent.WaitForExecutionFinishAsync(independentExecution);
      Task<SessionExecutionResult> replacementSettlement = target.WaitForExecutionFinishAsync(replacement);

      Assert.Equal(new StopReceipt(original, StopStatus.Settled, ExecutionOutcome.Completed),
          await target.RequestStopAsync(original).WaitAsync(TestTimeout));
      Assert.Equal(new StopReceipt(independentExecution, StopStatus.NotFound),
          await target.RequestStopAsync(independentExecution).WaitAsync(TestTimeout));
      Assert.Equal(new StopReceipt(replacement, StopStatus.NotFound),
          await independent.RequestStopAsync(replacement).WaitAsync(TestTimeout));
      Guid missing = Guid.NewGuid();
      Assert.Equal(new StopReceipt(missing, StopStatus.NotFound),
          await target.RequestStopAsync(missing).WaitAsync(TestTimeout));
      Assert.False(independentToken.IsCancellationRequested);
      Assert.False(replacementToken.IsCancellationRequested);
      Assert.False(independentSettlement.IsCompleted);
      Assert.False(replacementSettlement.IsCompleted);

      Assert.Equal(StopStatus.Requested,
          (await target.RequestStopAsync(replacement).WaitAsync(TestTimeout)).Status);
      await WaitForPauseAsync(target, replacement, replacementSettlement);
      Assert.False(independentToken.IsCancellationRequested);
      Assert.False(independentSettlement.IsCompleted);
      independentRelease.TrySetResult();
      Assert.Equal(ExecutionOutcome.Completed, (await independentSettlement.WaitAsync(TestTimeout)).Outcome);
    } finally {
      independentRelease.TrySetResult();
      replacementRelease.TrySetResult();
      await manager.ShutdownSessionsAsync().WaitAsync(TestTimeout);
    }

    async Task<Guid> StartAsync(PrimarySession session, string text) {
      UserMessageReceipt receipt = await session.SubmitUserMessageAsync(
          new(Guid.NewGuid(), 0, text, TestLlmSelection.Default));
      Assert.Equal(MessageAcceptance.Accepted, receipt.Acceptance);
      return Assert.IsType<Guid>(receipt.ExecutionId);
    }
  }

}
