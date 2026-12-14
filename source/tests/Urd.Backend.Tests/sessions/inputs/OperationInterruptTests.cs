using Microsoft.Data.Sqlite;
using Urd.Backend.Tests.Storage;
using Urd.Backend.Tests.Support;
using Urd.Core.Context;
using Urd.Core.Execution;
using Urd.Core.Providers;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Xunit;
using static Urd.Backend.Tests.Support.ScriptedResponses;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Sessions;

public sealed class OperationInterruptTests {
  [Fact]
  public async Task Schema71UpgradeRollsBackBeforeRetryAndPreservesExistingQueue() {
    using var database = new TemporaryDatabase();
    Guid sessionId = Guid.NewGuid();
    var prompt = Message("a saved queue entry from schema 71");
    var legacy = Message("an old admission with no operation generation");
    Guid oldRun = Guid.NewGuid();
    using (UrdStore store = TestStore.Open(database)) {
      store.Sessions.CreatePrimary(sessionId);
      store.UserMessages.Submit(sessionId, 0, legacy, accepting: true, oldRun);
      Assert.Equal(ExecutionOutcome.Failed, store.SessionExecutions.TryFinish(sessionId, oldRun, ExecutionOutcome.Failed)?.Outcome);
      store.PromptQueue.Enqueue(sessionId, prompt);
    }
    database.RecreateSchema(71, "CREATE VIEW prompt_queue_control AS SELECT 1;");
    database.AssertMigrationFails(71, "prompt_queue_control");
    Assert.Null(database.SchemaObjectType("session_operation_interrupts"));
    database.Execute("DROP VIEW prompt_queue_control;");

    using UrdStore reopened = database.OpenCurrent();
    var entered = Signal();
    var release = Signal();
    using var client = new ScriptedChatClient(token => Paused(entered, release, token));
    var session = new PrimarySession(reopened.Sessions.Read(sessionId)!, reopened, _ => client);
    Assert.Equal(OperationInterruptStatus.Requested,
        (await session.InterruptOperationAsync(new(SessionOperationKind.Prompt, prompt.SubmissionId))).Status);
    Assert.Equal(prompt, Assert.Single((await session.ReadPromptQueueAsync()).Entries).Submission);
    try {
      Guid successor = Assert.IsType<Guid>((await session.SubmitUserMessageAsync(Message("new generation"))).ExecutionId);
      await entered.Task.WaitAsync(TestTimeout);
      Assert.Equal(OperationInterruptStatus.Stale,
          (await session.InterruptOperationAsync(new(SessionOperationKind.Message, legacy.SubmissionId))).Status);
      SessionSnapshot snapshot = await session.ReadSnapshotAsync();
      Assert.Equal(successor, snapshot.UnsettledExecutionId);
      Assert.Equal(StopAction.Interrupt, snapshot.StopAction);
      Assert.False(snapshot.StopRequested);
    } finally {
      release.TrySetResult();
      await session.StopExecutionAsync().WaitAsync(TestTimeout);
    }
  }

  [Fact]
  public async Task QueueHoldAndOperationReceiptRollBackTogether() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    using var client = new ScriptedChatClient(Complete);
    var record = store.Sessions.CreatePrimary(Guid.NewGuid());
    var session = new PrimarySession(record, store, _ => client);
    var operation = new SessionOperation(SessionOperationKind.Prompt, Guid.NewGuid());
    database.Execute("""
        CREATE TRIGGER fail_interrupt_receipt BEFORE INSERT ON session_operation_interrupts
        BEGIN SELECT RAISE(ABORT, 'fixture'); END;
        """); // raw-sql: fail the receipt write after creating the queue checkpoint
    Assert.Throws<SqliteException>(() => store.UserMessages.Operations.HoldQueue(session.Id, operation));
    Assert.Null(store.UserMessages.Operations.ReadInterrupt(session.Id, operation));
    Assert.Null(store.UserMessages.Operations.ReadQueueHold(session.Id));

    database.Execute("DROP TRIGGER fail_interrupt_receipt;"); // raw-sql: remove the fixture's receipt failure
    var held = await session.InterruptOperationAsync(operation);
    Assert.Equal(OperationInterruptStatus.Requested, held.Status);
    Assert.Equal(held, await session.InterruptOperationAsync(operation));
    Assert.Equal(held.InterruptId, (await session.ReadSnapshotAsync()).PromptQueueInterruptId);
  }

  [Fact]
  public async Task InterruptBeforeFirstSendSurvivesReopenAndRetainedRefusalPreservesInput() {
    using var database = new TemporaryDatabase();
    var submission = Message("keep this draft");
    var operation = new SessionOperation(SessionOperationKind.Message, submission.SubmissionId);
    var prevented = new OperationInterruptReceipt(operation.Id, OperationInterruptStatus.Prevented);
    Guid sessionId = Guid.NewGuid();
    using var client = new ScriptedChatClient(Complete);
    using (UrdStore store = TestStore.Open(database)) {
      var session = new PrimarySession(store.Sessions.CreatePrimary(sessionId), store, _ => client);
      Assert.Equal(prevented, await session.InterruptOperationAsync(operation));
    }
    using UrdStore reopened = UrdStore.Open(database.Path);
    reopened.RecoverInterruptedExecutions();
    await using var manager = new SessionManager(reopened, _ => client);
    PrimarySession restored = await manager.GetPrimaryAsync(sessionId);
    UserMessageReceipt refused = await restored.SubmitUserMessageAsync(submission);
    Assert.Equal(new UserMessageReceipt(sessionId, submission, MessageAcceptance.Refused, MessageRefusalReason.Stopping, null), refused);
    Assert.Equal(refused, await restored.ReadUserMessageReceiptAsync(operation.Id));
    Assert.Equal(refused, await restored.SubmitUserMessageAsync(submission));
    Assert.Equal(prevented, await restored.InterruptOperationAsync(operation));
    Assert.Null((await restored.ReadSnapshotAsync()).UnsettledExecutionId);
    Assert.Equal(0, client.Calls);
  }

  [Fact]
  public async Task SendInterruptCannotCrossResumeGenerationButNewSteeringCanInterruptItsOwner() {
    var initial = Signal();
    var restarted = Signal();
    var release = Signal();
    int calls = 0;
    var client = new ScriptedChatClient(token => Paused(
        Interlocked.Increment(ref calls) == 1 ? initial : restarted, release, token));
    await using var fixture = new ExecutionFixture(client);
    PrimarySession session = fixture.Session;
    var original = Message("start this run");
    var oldSteering = Message("steer its original generation");
    Guid run = Assert.IsType<Guid>((await session.SubmitUserMessageAsync(original)).ExecutionId);
    try {
      await initial.Task.WaitAsync(TestTimeout);
      Assert.Equal(run, (await session.SubmitUserMessageAsync(oldSteering)).ExecutionId);
      var originalOperation = new SessionOperation(SessionOperationKind.Message, original.SubmissionId);
      OperationInterruptReceipt first = await session.InterruptOperationAsync(originalOperation).WaitAsync(TestTimeout);
      Assert.Equal(OperationInterruptStatus.Requested, first.Status);
      Assert.Equal(run, first.ExecutionId);
      Assert.Equal(first.InterruptId, (await WaitForPauseAsync(session, run)).InterruptId);
      var resume = new ContinuationSubmission(Guid.NewGuid(), 0, run, TestLlmSelection.Default, true, first.InterruptId);
      Assert.Equal(run, (await session.ContinueAsync(resume))?.ExecutionId);
      await restarted.Task.WaitAsync(TestTimeout);
      Assert.Equal(first, await session.InterruptOperationAsync(originalOperation));
      Assert.Equal(OperationInterruptStatus.Stale,
          (await session.InterruptOperationAsync(new(SessionOperationKind.Message, oldSteering.SubmissionId))).Status);
      Assert.False((await session.ReadSnapshotAsync()).StopRequested);

      var currentSteering = Message("steer the resumed generation");
      Assert.Equal(run, (await session.SubmitUserMessageAsync(currentSteering)).ExecutionId);
      var stop = await session.InterruptOperationAsync(new(SessionOperationKind.Message, currentSteering.SubmissionId));
      Assert.Equal(OperationInterruptStatus.Requested, stop.Status);
      Assert.Equal(run, stop.ExecutionId);
      Assert.NotEqual(first.InterruptId, stop.InterruptId);
      await WaitForPauseAsync(session, run);
      Assert.Equal(2, client.Calls);
    } finally {
      release.TrySetResult();
    }
  }

  [Fact]
  public async Task OrdinaryContinueCanBeInterruptedOnEitherSideOfAdmission() {
    var continued = Signal();
    var release = Signal();
    int calls = 0;
    var client = new ScriptedChatClient(token => Interlocked.Increment(ref calls) == 1
        ? Complete(token) : Paused(continued, release, token));
    await using var fixture = new ExecutionFixture(client);
    PrimarySession session = fixture.Session;
    Guid preceding = await fixture.StartExecutionAsync("settled context");
    await session.WaitForExecutionFinishAsync(preceding).WaitAsync(TestTimeout);
    var blocked = new ContinuationSubmission(Guid.NewGuid(), 0, preceding, TestLlmSelection.Default, false);
    var operation = new SessionOperation(SessionOperationKind.Continuation, blocked.OperationId);
    try {
      Assert.Equal(OperationInterruptStatus.Prevented, (await session.InterruptOperationAsync(operation)).Status);
      Assert.Null(await session.ContinueAsync(blocked));
      Assert.Null(await session.ReadContinuationReceiptAsync(operation.Id));
      var admitted = blocked with { OperationId = Guid.NewGuid() };
      Assert.Equal(admitted.OperationId, (await session.ContinueAsync(admitted))?.ExecutionId);
      await continued.Task.WaitAsync(TestTimeout);
      var stop = await session.InterruptOperationAsync(operation with { Id = admitted.OperationId });
      Assert.Equal(OperationInterruptStatus.Requested, stop.Status);
      Assert.Equal(admitted.OperationId, stop.ExecutionId);
      await WaitForPauseAsync(session, admitted.OperationId);
    } finally {
      release.TrySetResult();
    }
  }

  [Fact]
  public async Task QueueInterruptHoldsDelayedEnqueueAcrossRestartAndResumeIsAddressedThroughDispatch() {
    using var database = new TemporaryDatabase();
    Guid sessionId = Guid.NewGuid();
    var prompt = Message("queued while held");
    var interrupt = new SessionOperation(SessionOperationKind.Prompt, prompt.SubmissionId);
    var started = Signal();
    var release = Signal();
    using var client = new ScriptedChatClient(token => Paused(started, release, token));
    OperationInterruptReceipt held;
    Guid checkpoint;
    using (UrdStore store = TestStore.Open(database)) {
      var session = new PrimarySession(store.Sessions.CreatePrimary(sessionId), store, _ => client);
      held = await session.InterruptOperationAsync(interrupt);
      Assert.Equal(OperationInterruptStatus.Requested, held.Status);
      Assert.Null(held.ExecutionId);
      checkpoint = Assert.IsType<Guid>(held.InterruptId);
      Assert.Equal(PromptQueueStatus.Queued, (await session.QueuePromptAsync(prompt)).Status);
      await AssertPromptQueueAsync(session, held: true, [prompt]);
    }
    using UrdStore reopened = UrdStore.Open(database.Path);
    reopened.RecoverInterruptedExecutions();
    await using var manager = new SessionManager(reopened, _ => client);
    PrimarySession restored = await manager.GetPrimaryAsync(sessionId);
    try {
      await restored.OpenPromptQueueAsync();
      SessionSnapshot paused = await restored.ReadSnapshotAsync();
      Assert.Equal(checkpoint, paused.PromptQueueInterruptId);
      Assert.Null(paused.UnsettledExecutionId);
      await AssertPromptQueueAsync(restored, held: true, [prompt]);
      Assert.Equal(0, client.Calls);
      var abandoned = new SessionOperation(SessionOperationKind.QueueResume, Guid.NewGuid());
      Assert.Equal(OperationInterruptStatus.Prevented, (await restored.InterruptOperationAsync(abandoned)).Status);
      Assert.Equal(PromptQueueResumeStatus.Stale, (await restored.ResumePromptQueueAsync(checkpoint, abandoned.Id)).Status);
      Assert.Equal(checkpoint, (await restored.ReadSnapshotAsync()).PromptQueueInterruptId);

      var resume = abandoned with { Id = Guid.NewGuid() };
      PromptQueueResumeReceipt resumed = await restored.ResumePromptQueueAsync(checkpoint, resume.Id);
      Assert.Equal(PromptQueueResumeStatus.Released, resumed.Status);
      await started.Task.WaitAsync(TestTimeout);
      Assert.Equal(held, await restored.InterruptOperationAsync(interrupt));
      Assert.Equal(resumed, await restored.ResumePromptQueueAsync(checkpoint, resume.Id));
      await Assert.ThrowsAsync<UserMessageConflictException>(() => restored.ResumePromptQueueAsync(Guid.NewGuid(), resume.Id));
      var stopped = await restored.InterruptOperationAsync(resume);
      Assert.Equal(OperationInterruptStatus.Requested, stopped.Status);
      Guid run = Assert.IsType<Guid>(stopped.ExecutionId);
      Assert.Equal(stopped.InterruptId, (await WaitForPauseAsync(restored, run)).InterruptId);
      Assert.True((await restored.ReadPromptQueueAsync().WaitAsync(TestTimeout)).Held);
      Assert.Equal(1, client.Calls);
    } finally {
      release.TrySetResult();
    }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task InterruptedUnseenPromptCannotEscapeExecutionCheckpoint(bool enqueueBeforeResume) {
    var entered = Signal();
    var resumed = Signal();
    var release = Signal();
    int calls = 0;
    using var client = new ScriptedChatClient(token => Paused(
        Interlocked.Increment(ref calls) == 1 ? entered : resumed, release, token));
    await using var fixture = new ExecutionFixture(client);
    PrimarySession session = fixture.Session;
    Guid run = await fixture.StartExecutionAsync("checkpoint owner");
    var prompt = Message("delayed prompt");
    var operation = new SessionOperation(SessionOperationKind.Prompt, prompt.SubmissionId);
    try {
      await entered.Task.WaitAsync(TestTimeout);
      StopReceipt stop = await session.RequestStopAsync(run, StopAction.Interrupt);
      await WaitForPauseAsync(session, run);
      var receipt = await session.InterruptOperationAsync(operation);
      if (enqueueBeforeResume)
        await session.QueuePromptAsync(prompt);
      var continuation = new ContinuationSubmission(Guid.NewGuid(), 0, run, TestLlmSelection.Default, true, stop.InterruptId);
      Assert.Equal(run, (await session.ContinueAsync(continuation))?.ExecutionId);
      await resumed.Task.WaitAsync(TestTimeout);
      if (!enqueueBeforeResume) {
        await session.QueuePromptAsync(prompt);
        await AssertPromptQueueAsync(session, held: true, [prompt]);
        Assert.False((await session.ReadSnapshotAsync()).StopRequested);
      } else {
        await session.QueuePromptAsync(prompt); // Retrying an existing enqueue must not rehold it.
        Assert.Null((await session.ReadSnapshotAsync()).PromptQueueInterruptId);
      }
      Assert.Equal(OperationInterruptStatus.Requested, receipt.Status);
      Assert.Equal(stop.InterruptId, receipt.InterruptId);
      Assert.Equal(receipt, await session.InterruptOperationAsync(operation));
    } finally {
      release.TrySetResult();
    }
  }

  [Fact]
  public async Task DelayedEnqueueAndReholdRollBackTogether() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    using var client = new ScriptedChatClient(Complete);
    var session = new PrimarySession(store.Sessions.CreatePrimary(Guid.NewGuid()), store, _ => client);
    var prompt = Message("transactional late enqueue");
    var operation = new SessionOperation(SessionOperationKind.Prompt, prompt.SubmissionId);
    var interrupted = await session.InterruptOperationAsync(operation);
    await session.ResumePromptQueueAsync(Assert.IsType<Guid>(interrupted.InterruptId), Guid.NewGuid());
    database.Execute("""
        CREATE TRIGGER fail_delayed_hold BEFORE INSERT ON prompt_queue_control
        BEGIN SELECT RAISE(ABORT, 'fixture'); END;
        """); // raw-sql: fail the rehold after inserting the delayed prompt
    Assert.Throws<SqliteException>(() => store.PromptQueue.Enqueue(session.Id, prompt));
    Assert.Null(store.PromptQueue.ReadReceipt(session.Id, prompt.SubmissionId));
    Assert.Null(store.UserMessages.Operations.ReadQueueHold(session.Id));
    database.Execute("DROP TRIGGER fail_delayed_hold;"); // raw-sql: permit retry
    Assert.Equal(PromptQueueStatus.Queued, (await session.QueuePromptAsync(prompt)).Status);
    await AssertPromptQueueAsync(session, held: true, [prompt]);
  }

  [Fact]
  public async Task DelayedPromptReholdSurvivesRestart() {
    using var database = new TemporaryDatabase();
    using var client = new ScriptedChatClient(Complete);
    Guid sessionId = Guid.NewGuid();
    var prompt = Message("enqueue after restart");
    var operation = new SessionOperation(SessionOperationKind.Prompt, prompt.SubmissionId);
    OperationInterruptReceipt interrupted;
    using (UrdStore store = TestStore.Open(database)) {
      var session = new PrimarySession(store.Sessions.CreatePrimary(sessionId), store, _ => client);
      interrupted = await session.InterruptOperationAsync(operation);
      Assert.Equal(PromptQueueResumeStatus.Released, (await session.ResumePromptQueueAsync(
          Assert.IsType<Guid>(interrupted.InterruptId), Guid.NewGuid())).Status);
    }
    Guid newHold;
    using (UrdStore store = UrdStore.Open(database.Path)) {
      store.RecoverInterruptedExecutions();
      var session = new PrimarySession(store.Sessions.Read(sessionId)!, store, _ => client);
      await session.QueuePromptAsync(prompt);
      newHold = Assert.IsType<Guid>((await session.ReadSnapshotAsync()).PromptQueueInterruptId);
      Assert.Equal(interrupted, await session.InterruptOperationAsync(operation));
    }
    using (UrdStore store = UrdStore.Open(database.Path)) {
      store.RecoverInterruptedExecutions();
      var session = new PrimarySession(store.Sessions.Read(sessionId)!, store, _ => client);
      await session.OpenPromptQueueAsync();
      Assert.Equal(newHold, (await session.ReadSnapshotAsync()).PromptQueueInterruptId);
      await AssertPromptQueueAsync(session, held: true, [prompt]);
      Assert.Equal(0, client.Calls);
    }
  }

  [Fact]
  public async Task DelayedPromptAfterEmptyQueueReleaseIsReheldWithoutStoppingOtherWork() {
    var entered = Signal();
    var release = Signal();
    using var client = new ScriptedChatClient(token => Paused(entered, release, token));
    await using var fixture = new ExecutionFixture(client);
    PrimarySession session = fixture.Session;
    var prompt = Message("late enqueue");
    var operation = new SessionOperation(SessionOperationKind.Prompt, prompt.SubmissionId);
    try {
      var stopped = await session.InterruptOperationAsync(operation);
      Guid checkpoint = Assert.IsType<Guid>(stopped.InterruptId);
      Assert.Equal(PromptQueueResumeStatus.Released,
          (await session.ResumePromptQueueAsync(checkpoint, Guid.NewGuid())).Status);
      Guid unrelated = await fixture.StartExecutionAsync("unrelated work");
      await entered.Task.WaitAsync(TestTimeout);
      await session.QueuePromptAsync(prompt);
      await AssertPromptQueueAsync(session, held: true, [prompt]);
      var snapshot = await session.ReadSnapshotAsync();
      Assert.Equal(unrelated, snapshot.UnsettledExecutionId);
      Assert.False(snapshot.StopRequested);
      Guid reheld = Assert.IsType<Guid>(snapshot.PromptQueueInterruptId);
      Assert.NotEqual(checkpoint, reheld);
      Assert.Equal(stopped, await session.InterruptOperationAsync(operation));
      Assert.Equal(PromptQueueResumeStatus.Released,
          (await session.ResumePromptQueueAsync(reheld, Guid.NewGuid())).Status);
      await session.QueuePromptAsync(prompt);
      Assert.Null((await session.ReadSnapshotAsync()).PromptQueueInterruptId);
    } finally {
      release.TrySetResult();
    }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task DelayedPromptUsesExistingDifferentCheckpoint(bool executionCheckpoint) {
    var entered = Signal();
    var release = Signal();
    using var client = new ScriptedChatClient(token => Paused(entered, release, token));
    await using var fixture = new ExecutionFixture(client);
    PrimarySession session = fixture.Session;
    var prompt = Message("protected by the later checkpoint");
    var first = await session.InterruptOperationAsync(new(SessionOperationKind.Prompt, prompt.SubmissionId));
    await session.ResumePromptQueueAsync(Assert.IsType<Guid>(first.InterruptId), Guid.NewGuid());
    try {
      Guid? otherCheckpoint;
      if (executionCheckpoint) {
        Guid run = await fixture.StartExecutionAsync("other generation");
        await entered.Task.WaitAsync(TestTimeout);
        otherCheckpoint = (await session.RequestStopAsync(run, StopAction.Interrupt)).InterruptId;
        await WaitForPauseAsync(session, run);
      } else {
        otherCheckpoint = (await session.InterruptOperationAsync(new(SessionOperationKind.Prompt, Guid.NewGuid()))).InterruptId;
      }
      await session.QueuePromptAsync(prompt);
      var snapshot = await session.ReadSnapshotAsync();
      if (executionCheckpoint) {
        Assert.Equal(otherCheckpoint, snapshot.InterruptId);
        Assert.Null(snapshot.PromptQueueInterruptId);
      } else {
        Assert.Equal(otherCheckpoint, snapshot.PromptQueueInterruptId);
      }
      await AssertPromptQueueAsync(session, held: true, [prompt]);
    } finally {
      release.TrySetResult();
    }
  }

  [Fact]
  public async Task EmptyQueueReleaseCannotInterruptAnUnrelatedLaterSend() {
    var started = Signal();
    var release = Signal();
    var client = new ScriptedChatClient(token => Paused(started, release, token));
    await using var fixture = new ExecutionFixture(client);
    PrimarySession session = fixture.Session;
    var hold = await session.InterruptOperationAsync(new(SessionOperationKind.Prompt, Guid.NewGuid()));
    Guid checkpoint = Assert.IsType<Guid>(hold.InterruptId);
    Guid releaseId = Guid.NewGuid();
    Assert.Equal(PromptQueueResumeStatus.Released, (await session.ResumePromptQueueAsync(checkpoint, releaseId)).Status);
    Assert.False((await session.ReadPromptQueueAsync()).Held);
    Assert.Null((await session.ReadSnapshotAsync()).PromptQueueResumeOperationId);
    var prompt = Message("unrelated send");
    try {
      await session.QueuePromptAsync(prompt);
      await started.Task.WaitAsync(TestTimeout);
      Assert.Equal(OperationInterruptStatus.Stale,
          (await session.InterruptOperationAsync(new(SessionOperationKind.QueueResume, releaseId))).Status);
      Assert.False((await session.ReadSnapshotAsync()).StopRequested);
      var stopped = await session.InterruptOperationAsync(new(SessionOperationKind.Prompt, prompt.SubmissionId));
      Assert.Equal(OperationInterruptStatus.Requested, stopped.Status);
      await WaitForPauseAsync(session, Assert.IsType<Guid>(stopped.ExecutionId));
    } finally {
      release.TrySetResult();
    }
  }

  [Fact]
  public async Task ReinterruptAfterQueueReleaseButBeforeDispatchCancelsOnlyThatRelease() {
    await using var fixture = new ExecutionFixture(new ScriptedChatClient(Complete));
    PrimarySession session = fixture.Session;
    var selection = TestLlmSelection.Create(TestLlmSelection.Default.Connection with { Authentication = AuthenticationMethod.ApiKey });
    var prompt = Message("await the locked vault") with { LlmSelection = selection };
    var operation = new SessionOperation(SessionOperationKind.Prompt, prompt.SubmissionId);
    Assert.Equal(PromptQueueStatus.Queued, (await session.QueuePromptAsync(prompt)).Status);
    var held = await session.InterruptOperationAsync(operation);
    Guid checkpoint = Assert.IsType<Guid>(held.InterruptId);
    Assert.Null(held.ExecutionId);
    var resume = new SessionOperation(SessionOperationKind.QueueResume, Guid.NewGuid());
    var released = await session.ResumePromptQueueAsync(checkpoint, resume.Id);
    Assert.Equal(PromptQueueResumeStatus.Released, released.Status);
    Assert.Equal(resume.Id, (await session.ReadSnapshotAsync()).PromptQueueResumeOperationId);
    var reheld = await session.InterruptOperationAsync(resume);
    Assert.Equal(OperationInterruptStatus.Requested, reheld.Status);
    Assert.Null(reheld.ExecutionId);
    Guid replacement = Assert.IsType<Guid>(reheld.InterruptId);
    Assert.NotEqual(checkpoint, replacement);
    Assert.Equal(released, await session.ResumePromptQueueAsync(checkpoint, resume.Id));
    Assert.Equal(reheld, await session.InterruptOperationAsync(resume));
    SessionSnapshot snapshot = await session.ReadSnapshotAsync();
    Assert.Equal(replacement, snapshot.PromptQueueInterruptId);
    Assert.Null(snapshot.PromptQueueResumeOperationId);
    await AssertPromptQueueAsync(session, held: true, [prompt]);
    await session.ClearPromptQueueAsync();
    Assert.Equal(PromptQueueResumeStatus.Released, (await session.ResumePromptQueueAsync(replacement, Guid.NewGuid())).Status);
    Assert.False((await session.ReadPromptQueueAsync()).Held);
  }

  [Fact]
  public async Task EndingAnExactInterruptHoldsLaterQueuedPromptsUntilExplicitQueueResume() {
    TaskCompletionSource[] entered = [Signal(), Signal(), Signal(), Signal()];
    var allowProviderToFinish = Signal();
    int requests = 0;
    var client = new ScriptedChatClient(token => Paused(entered[Interlocked.Increment(ref requests) - 1],
        allowProviderToFinish, token));
    await using var fixture = new ExecutionFixture(client);
    PrimarySession session = fixture.Session;
    Guid run = await fixture.StartExecutionAsync("create an addressable interrupt checkpoint");
    try {
      await entered[0].Task.WaitAsync(TestTimeout);
      StopReceipt original = await session.RequestStopAsync(run, StopAction.Interrupt);
      await WaitForPauseAsync(session, run);
      var resume = new ContinuationSubmission(Guid.NewGuid(), 0, run, TestLlmSelection.Default, true, original.InterruptId);
      Assert.Equal(run, (await session.ContinueAsync(resume))?.ExecutionId);
      await entered[1].Task.WaitAsync(TestTimeout);
      var second = await session.InterruptOperationAsync(new(SessionOperationKind.Continuation, resume.OperationId));
      await WaitForPauseAsync(session, run);
      Assert.NotEqual(original.InterruptId, second.InterruptId);
      Assert.Equal(StopStatus.Stale, (await session.RequestStopAsync(run, StopAction.EndPaused,
          expectedInterruptId: original.InterruptId)).Status);
      Assert.Equal(second.InterruptId, (await session.ReadSnapshotAsync()).InterruptId);

      Assert.Equal(StopStatus.Requested, (await session.RequestStopAsync(run, StopAction.EndPaused,
          expectedInterruptId: second.InterruptId)).Status);
      Assert.Equal(ExecutionOutcome.Cancelled, (await session.WaitForExecutionFinishAsync(run)).Outcome);
      Guid queueHold = Assert.IsType<Guid>((await session.ReadSnapshotAsync()).PromptQueueInterruptId);
      var late = Message("arrived after the run ended");
      await session.QueuePromptAsync(late);
      await AssertPromptQueueAsync(session, held: true, [late]);
      Assert.Equal(2, client.Calls);

      Guid releaseId = Guid.NewGuid();
      Assert.Equal(PromptQueueResumeStatus.Released, (await session.ResumePromptQueueAsync(queueHold, releaseId)).Status);
      await entered[2].Task.WaitAsync(TestTimeout);
      Guid next = Assert.IsType<Guid>((await session.ReadUserMessageReceiptAsync(late.SubmissionId))?.ExecutionId);
      Assert.NotEqual(run, next);
      Assert.Equal(StopStatus.Settled, (await session.RequestStopAsync(run, StopAction.EndPaused)).Status);
      SessionSnapshot snapshot = await session.ReadSnapshotAsync();
      Assert.Equal(next, snapshot.UnsettledExecutionId);
      Assert.Null(snapshot.PromptQueueInterruptId);
      Assert.Equal(releaseId, snapshot.PromptQueueResumeOperationId);
      Assert.False(snapshot.StopRequested);

      var release = new SessionOperation(SessionOperationKind.QueueResume, releaseId);
      var stopped = await session.InterruptOperationAsync(release);
      Assert.Equal(next, stopped.ExecutionId);
      await WaitForPauseAsync(session, next);
      var restarted = new ContinuationSubmission(Guid.NewGuid(), 0, next, TestLlmSelection.Default, true, stopped.InterruptId);
      Assert.Equal(next, (await session.ContinueAsync(restarted))?.ExecutionId);
      snapshot = await session.ReadSnapshotAsync();
      Assert.Equal(restarted.OperationId, snapshot.ActiveResumeOperationId);
      Assert.Null(snapshot.PromptQueueResumeOperationId);
    } finally {
      allowProviderToFinish.TrySetResult();
    }
  }

  [Fact]
  public async Task QueueReleaseCannotClaimEarlierPromptRequeuedByAnUnrelatedRun() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    using var client = new ScriptedChatClient(Complete);
    var record = store.Sessions.CreatePrimary(Guid.NewGuid());
    Guid run = Guid.NewGuid();
    store.UserMessages.Submit(record.Id, 0, Message("unrelated run"), accepting: true, run);
    var earlier = Message("unclaimed steering for the unrelated run");
    store.PromptQueue.Enqueue(record.Id, earlier);
    Assert.Equal(run, store.PromptQueue.Admit(record.Id, 0, run).First?.ExecutionId);
    var selected = Message("the sole entry waiting when the queue is released");
    store.PromptQueue.Enqueue(record.Id, selected);
    var session = new PrimarySession(record, store, _ => client);
    Guid held = Assert.IsType<Guid>((await session.InterruptOperationAsync(new(SessionOperationKind.Prompt,
        selected.SubmissionId))).InterruptId);
    var release = new SessionOperation(SessionOperationKind.QueueResume, Guid.NewGuid());
    Assert.Equal(PromptQueueResumeStatus.Released, (await session.ResumePromptQueueAsync(held, release.Id)).Status);
    Assert.Equal(release.Id, (await session.ReadSnapshotAsync()).PromptQueueResumeOperationId);
    await session.StopAcceptingUserMessagesAsync();
    await session.ClearPromptQueueAsync(selected.SubmissionId);
    Assert.Null((await session.ReadSnapshotAsync()).PromptQueueResumeOperationId);
    Assert.Equal(ExecutionOutcome.Failed, store.SessionExecutions.TryFinish(record.Id, run, ExecutionOutcome.Failed)?.Outcome);

    Assert.Equal(OperationInterruptStatus.Stale, (await session.InterruptOperationAsync(release)).Status);
    PromptQueueView queue = await session.ReadPromptQueueAsync();
    Assert.False(queue.Held);
    Assert.Equal(earlier, Assert.Single(queue.Entries).Submission);
    Assert.Equal(0, client.Calls);
  }

  [Fact]
  public async Task RedispatchedPromptKeepsItsFirstGenerationForOperationInterrupt() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    var record = store.Sessions.CreatePrimary(Guid.NewGuid());
    Guid earlier = Guid.NewGuid();
    store.UserMessages.Submit(record.Id, 0, Message("the old initiator"), accepting: true, earlier);
    var prompt = Message("unclaimed steering requeued by failure");
    store.PromptQueue.Enqueue(record.Id, prompt);
    Assert.Equal(earlier, store.PromptQueue.Admit(record.Id, 0, earlier).First?.ExecutionId);
    Assert.Equal(ExecutionOutcome.Failed, store.SessionExecutions.TryFinish(record.Id, earlier, ExecutionOutcome.Failed)?.Outcome);

    var started = Signal();
    var release = Signal();
    using var client = new ScriptedChatClient(token => Paused(started, release, token));
    await using var manager = new SessionManager(store, _ => client);
    PrimarySession session = await manager.GetPrimaryAsync(record.Id);
    try {
      await manager.OpenPromptQueuesAsync(CancellationToken.None);
      await started.Task.WaitAsync(TestTimeout);
      var operation = new SessionOperation(SessionOperationKind.Prompt, prompt.SubmissionId);
      Assert.Equal(OperationInterruptStatus.Stale, (await session.InterruptOperationAsync(operation)).Status);
      SessionSnapshot snapshot = await session.ReadSnapshotAsync();
      Guid current = Assert.IsType<Guid>(snapshot.UnsettledExecutionId);
      Assert.NotEqual(earlier, current);
      Assert.Equal(StopAction.Interrupt, snapshot.StopAction);
      Assert.False(snapshot.StopRequested);
      Assert.Equal(StopStatus.Requested, (await session.RequestStopAsync(current, StopAction.Interrupt)).Status);
      await WaitForPauseAsync(session, current);
    } finally {
      release.TrySetResult();
    }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task RestartReholdsUndispatchedCapturedPromptsUnderAFreshCheckpoint(bool partiallyDispatched) {
    using var database = new TemporaryDatabase();
    using var client = new ScriptedChatClient(Complete);
    Guid sessionId = Guid.NewGuid();
    var selection = TestLlmSelection.Create(TestLlmSelection.Default.Connection with { Authentication = AuthenticationMethod.ApiKey });
    var prompt = Message("the vault keeps this entry undispatched") with { LlmSelection = selection };
    Guid checkpoint;
    var resume = new SessionOperation(SessionOperationKind.QueueResume, Guid.NewGuid());
    PromptQueueResumeReceipt released;
    using (UrdStore store = TestStore.Open(database)) {
      var session = new PrimarySession(store.Sessions.CreatePrimary(sessionId), store, _ => client);
      var held = await session.InterruptOperationAsync(new(SessionOperationKind.Prompt, prompt.SubmissionId));
      checkpoint = Assert.IsType<Guid>(held.InterruptId);
      if (partiallyDispatched)
        await session.QueuePromptAsync(Message("first item in the release"));
      await session.QueuePromptAsync(prompt);
      if (partiallyDispatched) {
        // Seed a committed partial dispatch without launching a driver in this disposable process.
        released = store.UserMessages.Operations.ReleaseQueue(sessionId, checkpoint, resume.Id, canRelease: true).Receipt;
        Guid first = Assert.IsType<Guid>(store.PromptQueue.Admit(sessionId, 0, null).First?.ExecutionId);
        Assert.Equal(ExecutionOutcome.Failed, store.SessionExecutions.TryFinish(sessionId, first, ExecutionOutcome.Failed)?.Outcome);
        Assert.Null((await session.ReadSnapshotAsync()).PromptQueueResumeOperationId);
      } else {
        released = await session.ResumePromptQueueAsync(checkpoint, resume.Id);
        Assert.Equal(resume.Id, (await session.ReadSnapshotAsync()).PromptQueueResumeOperationId);
      }
      Assert.Equal(PromptQueueResumeStatus.Released, released.Status);
      await session.StopAcceptingUserMessagesAsync();
    }
    using UrdStore reopened = UrdStore.Open(database.Path);
    reopened.RecoverInterruptedExecutions();
    await using var manager = new SessionManager(reopened, _ => client);
    PrimarySession restored = await manager.GetPrimaryAsync(sessionId);
    SessionSnapshot snapshot = await restored.ReadSnapshotAsync();
    Guid reheld = Assert.IsType<Guid>(snapshot.PromptQueueInterruptId);
    Assert.Null(snapshot.PromptQueueResumeOperationId);
    Assert.NotEqual(checkpoint, reheld);
    Assert.Equal(released, await restored.ResumePromptQueueAsync(checkpoint, resume.Id));
    Assert.Equal(OperationInterruptStatus.Stale, (await restored.InterruptOperationAsync(resume)).Status);
    Assert.Equal(reheld, (await restored.ReadSnapshotAsync()).PromptQueueInterruptId);
    await AssertPromptQueueAsync(restored, held: true, [prompt]);
    Assert.Equal(0, client.Calls);
  }

  [Fact]
  public async Task QueueOnlyHoldPreventsClaimByAnUnrelatedExecutionWithoutInterruptingIt() {
    var entered = Signal();
    var release = Signal();
    var client = new ScriptedChatClient(token => Paused(entered, release, token));
    await using var fixture = new ExecutionFixture(client);
    PrimarySession session = fixture.Session;
    Guid unrelated = await fixture.StartExecutionAsync("work with different ownership");
    var prompt = Message("not part of that work");
    try {
      await entered.Task.WaitAsync(TestTimeout);
      var held = await session.InterruptOperationAsync(new(SessionOperationKind.Prompt, prompt.SubmissionId));
      Assert.Equal(OperationInterruptStatus.Requested, held.Status);
      Assert.Null(held.ExecutionId);
      await session.QueuePromptAsync(prompt);
      release.TrySetResult();
      await AssertExecutionOutcomeAsync(session, unrelated, ExecutionOutcome.Completed);
      Assert.Equal(1, client.Calls);
      await AssertPromptQueueAsync(session, held: true, [prompt]);
    } finally {
      release.TrySetResult();
    }
  }

  [Fact]
  public async Task FailedSendRollsBackMessageGenerationAndPauseBeforeRetryAfterRestart() {
    using var database = new TemporaryDatabase();
    using var client = new ScriptedChatClient(Complete);
    Guid sessionId = Guid.NewGuid(), run = Guid.NewGuid();
    var initial = Message("paused");
    var submission = Message("resume");
    var operation = new SessionOperation(SessionOperationKind.Message, submission.SubmissionId);
    using (UrdStore store = TestStore.Open(database)) {
      var record = store.Sessions.CreatePrimary(sessionId);
      Assert.True(store.UserMessages.Submit(sessionId, 0, initial, accepting: true, run).NewlyAccepted);
      var cause = new PauseCause(PauseReason.Quota, TestLlmSelection.Default.Connection.Id, "fixture", () => true);
      var wait = store.Pauses.Register(new(sessionId, run, 0), cause, "main");
      var session = new PrimarySession(record, store, _ => client);
      database.Execute("""
          CREATE TRIGGER fail_resume AFTER DELETE ON execution_pauses
          BEGIN SELECT RAISE(ABORT, 'fixture'); END;
          """); // raw-sql: fail after writing the message, receipt and generation
      await Assert.ThrowsAsync<SqliteException>(() => session.SubmitUserMessageAsync(submission));
      Assert.Null(await session.ReadUserMessageReceiptAsync(operation.Id));
      Assert.Null(store.UserMessages.Operations.ReadExecution(sessionId, operation));
      Assert.Equal(initial.SubmissionId, Assert.Single(store.Snapshots.ReadPersisted(sessionId).PendingInputs).SubmissionId);
      Assert.Equal(PauseReason.Quota, Assert.Single(store.Pauses.ReadNotices(sessionId)).Reason);
      Assert.False(wait.Resume.Task.IsCompleted);
      Assert.Equal(0, client.Calls);
      database.Execute("DROP TRIGGER fail_resume;"); // raw-sql: remove the fixture's pause failure
    }

    using UrdStore reopened = UrdStore.Open(database.Path);
    reopened.RecoverInterruptedExecutions();
    await using var manager = new SessionManager(reopened, _ => client);
    PrimarySession restored = await manager.GetPrimaryAsync(sessionId);
    Assert.Equal(run, (await restored.SubmitUserMessageAsync(submission)).ExecutionId);
    await AssertExecutionOutcomeAsync(restored, run, ExecutionOutcome.Completed);
    Assert.NotNull(reopened.UserMessages.Operations.ReadExecution(sessionId, operation)?.Generation);
    Assert.Empty(reopened.Pauses.ReadNotices(sessionId));
    Assert.Equal(1, client.Calls);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task InitialInputPublicationFaultFencesRegisteredDriverWithoutSending(bool queued) {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    using var client = new ScriptedChatClient(Complete);
    var session = new HandoffPublicationFaultSession(store.Sessions.CreatePrimary(Guid.NewGuid()), store, client);
    var submission = Message("preserve the accepted input");
    Task<SessionExecutionResult>? finish = null;
    try {
      UserMessageReceipt? receipt;
      if (queued) {
        await session.QueueAsync(submission);
        using var deadline = new CancellationTokenSource(TestTimeout);
        while ((receipt = await session.ReadUserMessageReceiptAsync(submission.SubmissionId, deadline.Token)) is null)
          await Task.Delay(10, deadline.Token);
      } else {
        await Assert.ThrowsAsync<FormatException>(() => session.SendAsync(submission));
        receipt = await session.ReadUserMessageReceiptAsync(submission.SubmissionId);
      }
      Assert.Equal(MessageAcceptance.Accepted, receipt?.Acceptance);
      Guid run = Assert.IsType<Guid>(receipt?.ExecutionId);
      finish = session.WaitForExecutionFinishAsync(run);
      await Assert.ThrowsAsync<FormatException>(() => finish.WaitAsync(TestTimeout));
      if (!queued)
        Assert.Equal(receipt, await session.SendAsync(submission));
      Assert.Equal(0, client.Calls);
      Assert.True((await session.ReadSnapshotAsync()).RequiresRecovery);
    } finally {
      // On a regression the start latch is unreachable, so don't replace its timeout with a second wait.
      if (finish is { IsCompleted: true })
        await Assert.ThrowsAsync<AggregateException>(() => session.StopExecutionAsync().WaitAsync(TestTimeout));
    }
  }

  // The production PrimarySession calls these same admission methods. Throw once at the
  // status projection used by PublishChange, but only after the first driver is registered.
  private sealed class HandoffPublicationFaultSession(SessionRecord record, UrdStore store, ScriptedChatClient client)
      : SessionBase(record, SessionKind.Primary, store, selection => new(selection, client)) {
    private bool fail = true;

    protected override bool HasPendingUserQuestion {
      get {
        if (!fail || CurrentExecution is null)
          return false;
        fail = false;
        throw new FormatException("Input handoff publication failed.");
      }
    }

    internal override string SelectTitlePrompt(string[] prompts) => prompts[0];
    internal Task<UserMessageReceipt> SendAsync(UserMessageSubmission submission) => AdmitUserMessageAsync(submission);
    internal Task<PromptQueueReceipt> QueueAsync(UserMessageSubmission submission) => EnqueuePromptAsync(submission);
  }

  private static UserMessageSubmission Message(string text) => new(Guid.NewGuid(), 0, text, TestLlmSelection.Default);
}
