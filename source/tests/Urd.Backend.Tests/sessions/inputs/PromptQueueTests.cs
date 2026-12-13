using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.Providers;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Xunit;
using static Urd.Backend.Tests.Support.ScriptedResponses;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Sessions;

public sealed class PromptQueueTests {
  [Fact]
  public async Task ConcurrentRetriesPublishTheCommittedPromptTwiceButAdvanceQueueVersionOnce() {
    using var database = new TemporaryDatabase();
    using var store = TestStore.Open(database);
    using var client = new ScriptedChatClient(Complete);
    var session = new PrimarySession(store.Sessions.CreatePrimary(Guid.NewGuid()), store, _ => client);
    UserMessageSubmission prompt = MakePrompts(1)[0];
    var hold = await session.InterruptOperationAsync(new(SessionOperationKind.Prompt, prompt.SubmissionId));
    long version = Assert.IsType<long>((await session.ReadSnapshotAsync()).PromptQueueVersion);
    var published = new List<PromptQueueReceipt?>();
    using var subscription = await session.SubscribeAsync(_ =>
        published.Add(store.PromptQueue.ReadReceipt(session.Id, prompt.SubmissionId)), watched: true);
    published.Clear();

    Task<PromptQueueReceipt> first, retry;
    using (await session.LockAsync()) {
      first = session.QueuePromptAsync(prompt);
      retry = session.QueuePromptAsync(prompt);
    }
    var receipt = await first.WaitAsync(TestTimeout);
    Assert.Equal(receipt, await retry.WaitAsync(TestTimeout));
    Assert.Equal([receipt, receipt], published);
    SessionSnapshot snapshot = await session.ReadSnapshotAsync();
    Assert.Equal(version + 1, snapshot.PromptQueueVersion);
    Assert.Equal(hold.InterruptId, snapshot.PromptQueueInterruptId);
    await AssertPromptQueueAsync(session, held: true, [prompt]);
    Assert.Equal(0, client.Calls);
  }

  [Fact]
  public async Task ShutdownFencesBothNewAndRetriedEnqueuesWaitingForTheSessionLock() {
    using var database = new TemporaryDatabase();
    using var store = TestStore.Open(database);
    using var client = new ScriptedChatClient(Complete);
    await using var manager = new SessionManager(store, _ => client);
    PrimarySession session = await manager.CreatePrimaryAsync();
    UserMessageSubmission[] prompts = MakePrompts(2);
    await session.InterruptOperationAsync(new(SessionOperationKind.Prompt, prompts[0].SubmissionId));
    var receipt = await session.QueuePromptAsync(prompts[0]);

    Task<PromptQueueReceipt> fresh, retry;
    Task shutdown;
    using (await session.LockAsync()) {
      fresh = session.QueuePromptAsync(prompts[1]);
      retry = session.QueuePromptAsync(prompts[0]);
      shutdown = manager.ShutdownSessionsAsync();
    }
    await Assert.ThrowsAsync<InvalidOperationException>(() => fresh.WaitAsync(TestTimeout));
    await Assert.ThrowsAsync<InvalidOperationException>(() => retry.WaitAsync(TestTimeout));
    await shutdown.WaitAsync(TestTimeout);
    Assert.Equal(receipt, store.PromptQueue.ReadReceipt(session.Id, prompts[0].SubmissionId));
    Assert.Null(store.PromptQueue.ReadReceipt(session.Id, prompts[1].SubmissionId));
    Assert.Equal(0, client.Calls);
  }

  [Fact]
  public async Task PromptsQueuedWhileStopDrainsStayHeldAndCanBeRemoved() {
    var entered = Signal();
    var releaseProvider = Signal();
    var cleanupEntered = Signal();
    var releaseCleanup = Signal();
    var client = new ScriptedChatClient(token =>
        Paused(entered, releaseProvider, token, cleanupEntered, releaseCleanup));
    await using var fixture = new ExecutionFixture(client);
    PrimarySession session = fixture.Session;
    Guid run = await fixture.StartExecutionAsync("Interrupt this run");
    Task<SessionExecutionResult> draining = session.WaitForExecutionFinishAsync(run);
    UserMessageSubmission[] prompts = MakePrompts();
    try {
      await entered.Task.WaitAsync(TestTimeout);
      StopReceipt stop = await session.RequestStopAsync(run, StopAction.Interrupt).WaitAsync(TestTimeout);
      Assert.Equal(StopStatus.Requested, stop.Status);
      await cleanupEntered.Task.WaitAsync(TestTimeout);

      foreach (UserMessageSubmission prompt in prompts)
        Assert.Equal(new PromptQueueReceipt(session.Id, prompt, PromptQueueStatus.Queued),
            await session.QueuePromptAsync(prompt).WaitAsync(TestTimeout));
      await AssertPromptQueueAsync(session, held: true, prompts);
      Assert.False(draining.IsCompleted);
      Assert.Single(StoredDeliveries.Read(fixture.Database));
      Assert.Equal(1, client.Calls);
    } finally {
      releaseCleanup.TrySetResult();
      releaseProvider.TrySetResult();
    }

    await WaitForPauseAsync(session, run, draining);
    await AssertPromptQueueAsync(session, held: true, prompts);
    Assert.Equal(1, client.Calls);
    Assert.Single(StoredDeliveries.Read(fixture.Database));

    UserMessageSubmission removed = prompts[3];
    await session.ClearPromptQueueAsync(removed.SubmissionId);
    await AssertPromptQueueAsync(session, held: true, prompts.Where(prompt => prompt != removed));
    var removedReceipt = new PromptQueueReceipt(session.Id, removed, PromptQueueStatus.Removed);
    Assert.Equal(removedReceipt, await session.ReadPromptQueueReceiptAsync(removed.SubmissionId));
    Assert.Equal(removedReceipt, await session.QueuePromptAsync(removed));
    await Assert.ThrowsAsync<UserMessageConflictException>(() =>
        session.QueuePromptAsync(removed with { Text = "Stale retry with changed text" }));

    await session.ClearPromptQueueAsync();
    await AssertPromptQueueAsync(session, held: true, []);
    await AssertPromptReceiptsAsync(session, prompts, PromptQueueStatus.Removed);
    Assert.Empty((await session.ReadNotSentInputsAsync()).Inputs);
    Assert.Single(StoredDeliveries.Read(fixture.Database));
    Assert.Equal(1, client.Calls);
  }

  [Fact]
  public async Task ResumeAcceptsDuringInterruptCleanupButWaitsToDispatch() {
    var entered = Signal();
    var releaseProvider = Signal();
    var cleanupEntered = Signal();
    var releaseCleanup = Signal();
    var resumed = Signal();
    var releaseResumed = Signal();
    var dispatched = Signal();
    var releaseDispatch = Signal();
    int requests = 0;
    var client = new ScriptedChatClient(token => Interlocked.Increment(ref requests) switch {
      1 => Paused(entered, releaseProvider, token, cleanupEntered, releaseCleanup),
      2 => Paused(resumed, releaseResumed, token),
      _ => Paused(dispatched, releaseDispatch, token)
    });
    await using var fixture = new ExecutionFixture(client);
    PrimarySession session = fixture.Session;
    Guid run = await fixture.StartExecutionAsync("Interrupt this run");
    Task<SessionExecutionResult> draining = session.WaitForExecutionFinishAsync(run);
    UserMessageSubmission queued = MakePrompts(count: 1)[0];
    try {
      await entered.Task.WaitAsync(TestTimeout);
      StopReceipt stop = await session.RequestStopAsync(run, StopAction.Interrupt);
      Assert.Equal(StopStatus.Requested, stop.Status);
      Guid interrupt = Assert.IsType<Guid>(stop.InterruptId);
      await cleanupEntered.Task.WaitAsync(TestTimeout);
      await session.QueuePromptAsync(queued);
      await AssertPromptQueueAsync(session, held: true, [queued]);
      SessionSnapshot paused = await session.ReadSnapshotAsync();
      Assert.True(paused.StopRequested);
      Assert.True(paused.CanContinue);
      Assert.Equal(interrupt, paused.InterruptId);
      var resume = new ContinuationSubmission(Guid.NewGuid(), 0, run, TestLlmSelection.Default,
          ResumePaused: true, ExpectedInterruptId: interrupt);
      Assert.Null(await session.ContinueAsync(resume with { ExpectedInterruptId = null }));
      Assert.Null(await session.ContinueAsync(resume with { ExpectedInterruptId = Guid.NewGuid() }));
      var expected = new ContinuationReceipt(session.Id, resume.OperationId, run);
      Task<ContinuationReceipt?> first, retry;
      using (await session.LockAsync()) {
        first = session.ContinueAsync(resume);
        retry = session.ContinueAsync(resume);
      }
      Assert.Equal(expected, await first.WaitAsync(TestTimeout));
      Assert.Equal(expected, await retry.WaitAsync(TestTimeout));
      Assert.Equal(expected, await session.ReadContinuationReceiptAsync(resume.OperationId));
      await Assert.ThrowsAsync<UserMessageConflictException>(() => session.ContinueAsync(resume with { ExpectedInterruptId = null }));
      SessionSnapshot pending = await session.ReadSnapshotAsync();
      Assert.False(pending.CanContinue);
      Assert.Equal(StopAction.Interrupt, pending.StopAction);
      Assert.Equal(resume.OperationId, pending.PendingResumeOperationId);
      await AssertPromptQueueAsync(session, held: true, [queued]);
      Assert.False(draining.IsCompleted);
      Assert.Equal(1, client.Calls);
      Assert.Single(StoredDeliveries.Read(fixture.Database));

      releaseCleanup.TrySetResult();
      await resumed.Task.WaitAsync(TestTimeout);
      SessionSnapshot running = await session.ReadSnapshotAsync();
      Assert.Equal(run, running.UnsettledExecutionId);
      Assert.Null(running.PendingResumeOperationId);
      Assert.Null(running.InterruptId);
      // The recovered original request is immutable. Steering hits its next safe boundary.
      Assert.DoesNotContain(client.LastRequest, message => message.Role == ChatRole.User && message.Text == queued.Text);
      releaseResumed.TrySetResult();
      await dispatched.Task.WaitAsync(TestTimeout);
      Assert.Single(client.LastRequest, message => message.Role == ChatRole.User && message.Text == queued.Text);
    } finally {
      releaseCleanup.TrySetResult();
      releaseProvider.TrySetResult();
      releaseResumed.TrySetResult();
      releaseDispatch.TrySetResult();
    }

    await AssertExecutionOutcomeAsync(session, run, ExecutionOutcome.Completed);
    Assert.Equal(new PromptQueueReceipt(session.Id, queued, PromptQueueStatus.Dispatched),
        await session.ReadPromptQueueReceiptAsync(queued.SubmissionId));
    await AssertPromptQueueAsync(session, held: false, []);
    Assert.Equal(3, client.Calls);
  }

  [Fact]
  public async Task ProviderFailureDoesNotLoseAdmittedButUnclaimedPrompt() {
    var entered = Signal();
    var fail = Signal();
    var dispatched = Signal();
    var release = Signal();
    int requests = 0;
    var client = new ScriptedChatClient(token => Interlocked.Increment(ref requests) == 1
        ? FailAfterRelease(entered, fail, token) : Paused(dispatched, release, token));
    await using var fixture = new ExecutionFixture(client);
    PrimarySession session = fixture.Session;
    UserMessageSubmission queued = MakePrompts(count: 1)[0];
    Guid run = await fixture.StartExecutionAsync("This request will fail");
    Guid next;
    try {
      await entered.Task.WaitAsync(TestTimeout);
      await session.QueuePromptAsync(queued);
      Assert.Equal(run, await WaitForAdmissionAsync(session, queued.SubmissionId));
      Assert.Null(Assert.Single(StoredDeliveries.Read(fixture.Database), input => input.SubmissionId == queued.SubmissionId).RequestId);

      fail.TrySetResult();
      await AssertExecutionOutcomeAsync(session, run, ExecutionOutcome.Failed);
      PromptQueueReceipt receipt = Assert.IsType<PromptQueueReceipt>(await session.ReadPromptQueueReceiptAsync(queued.SubmissionId));
      Assert.NotEqual(PromptQueueStatus.Removed, receipt.Status);
      await dispatched.Task.WaitAsync(TestTimeout);
      next = Assert.IsType<Guid>((await session.ReadSnapshotAsync()).UnsettledExecutionId);
      Assert.NotEqual(run, next);
      Assert.Single(client.LastRequest, message => message.Role == ChatRole.User && message.Text == queued.Text);
    } finally {
      fail.TrySetResult();
      release.TrySetResult();
    }

    await AssertExecutionOutcomeAsync(session, next, ExecutionOutcome.Completed);
    Assert.Equal(new PromptQueueReceipt(session.Id, queued, PromptQueueStatus.Dispatched),
        await session.ReadPromptQueueReceiptAsync(queued.SubmissionId));
    Assert.Single(StoredDeliveries.Read(fixture.Database), input => input.SubmissionId == queued.SubmissionId);
    Assert.Equal(2, client.Calls);
  }

  private static async IAsyncEnumerable<ChatResponseUpdate> FailAfterRelease(TaskCompletionSource entered,
      TaskCompletionSource fail, [EnumeratorCancellation] CancellationToken token) {
    yield return Text("partial failure");
    entered.TrySetResult();
    await fail.Task.WaitAsync(token);
    throw new ProviderOperationException(ProviderFailure.ProviderUnavailable);
  }

  [Fact]
  public async Task ClearRemovesUnclaimedPromptsWithoutInterruptingAClaimedPrompt() {
    var providerEntered = Signal();
    var releaseProvider = Signal();
    int requests = 0;
    var client = new ScriptedChatClient(token => Interlocked.Increment(ref requests) == 1
        ? Paused(providerEntered, releaseProvider, token) : Complete(token));
    await using var fixture = new ExecutionFixture(client);
    PrimarySession session = fixture.Session;
    UserMessageSubmission[] prompts = MakePrompts(count: 3);
    Guid run;
    try {
      await session.QueuePromptAsync(prompts[0]);
      await providerEntered.Task.WaitAsync(TestTimeout);
      run = await WaitForAdmissionAsync(session, prompts[0].SubmissionId);
      await session.QueuePromptAsync(prompts[1]);
      await session.QueuePromptAsync(prompts[2]);
      Assert.Equal(run, await WaitForAdmissionAsync(session, prompts[2].SubmissionId));
      StoredDelivery[] inputs = StoredDeliveries.Read(fixture.Database).ToArray();
      Assert.Equal(prompts.Select(prompt => prompt.SubmissionId), inputs.Select(input => input.SubmissionId));
      Assert.NotNull(inputs[0].RequestId);
      Assert.All(inputs.Skip(1), input => Assert.Null(input.RequestId));
      await AssertPromptQueueAsync(session, held: false, prompts[1..]);
      long version = Assert.IsType<long>((await session.ReadSnapshotAsync()).PromptQueueVersion);
      Assert.Equal(PromptQueueStatus.Queued, (await session.QueuePromptAsync(prompts[1])).Status);
      await session.ClearPromptQueueAsync(prompts[0].SubmissionId);
      await AssertPromptQueueAsync(session, held: false, prompts[1..]);
      Assert.Equal(version, (await session.ReadSnapshotAsync()).PromptQueueVersion);
      await session.ClearPromptQueueAsync(prompts[1].SubmissionId);
      await AssertPromptQueueAsync(session, held: false, prompts[2..]);
      Assert.NotEqual(version, (await session.ReadSnapshotAsync()).PromptQueueVersion);
      await session.ClearPromptQueueAsync();
      await AssertPromptQueueAsync(session, held: false, []);
      Assert.False((await session.ReadSnapshotAsync()).StopRequested);
      await AssertPromptReceiptsAsync(session, [prompts[0]], PromptQueueStatus.Dispatched);
      await AssertPromptReceiptsAsync(session, prompts[1..], PromptQueueStatus.Removed);
    } finally {
      releaseProvider.TrySetResult();
    }

    await AssertExecutionOutcomeAsync(session, run, ExecutionOutcome.Completed);
    Assert.Equal(prompts[0].Text, Assert.Single(Assert.Single(client.Requests), message => message.Role == ChatRole.User).Text);
    Assert.Empty((await session.ReadNotSentInputsAsync()).Inputs);
  }

  [Fact]
  public async Task EndingAnInterruptKeepsAnAlreadyAdmittedButUnclaimedPromptHeld() {
    var firstEntered = Signal();
    var releaseFirst = Signal();
    var nextEntered = Signal();
    var releaseNext = Signal();
    int requests = 0;
    var client = new ScriptedChatClient(token => Interlocked.Increment(ref requests) == 1
        ? Paused(firstEntered, releaseFirst, token) : Paused(nextEntered, releaseNext, token));
    await using var fixture = new ExecutionFixture(client);
    PrimarySession session = fixture.Session;
    UserMessageSubmission queued = MakePrompts(count: 1)[0];
    Guid run = await fixture.StartExecutionAsync("Interrupt before the queued steering is claimed");
    Guid nextRun;
    try {
      await firstEntered.Task.WaitAsync(TestTimeout);
      await session.QueuePromptAsync(queued);
      Assert.Equal(run, await WaitForAdmissionAsync(session, queued.SubmissionId));
      StoredDelivery pending = Assert.Single(StoredDeliveries.Read(fixture.Database),
          delivery => delivery.SubmissionId == queued.SubmissionId);
      Assert.Null(pending.RequestId);

      Assert.Equal(StopStatus.Requested, (await session.RequestStopAsync(run, StopAction.Interrupt)).Status);
      SessionSnapshot paused = await WaitForPauseAsync(session, run);
      await AssertPromptQueueAsync(session, held: true, [queued]);
      Assert.Equal(1, client.Calls);
      Assert.Equal(StopStatus.Requested, (await session.RequestStopAsync(run, StopAction.EndPaused,
          expectedInterruptId: paused.InterruptId)).Status);
      await AssertExecutionOutcomeAsync(session, run, ExecutionOutcome.Cancelled);
      await AssertPromptQueueAsync(session, held: true, [queued]);
      Guid queueInterrupt = Assert.IsType<Guid>((await session.ReadSnapshotAsync()).PromptQueueInterruptId);
      Assert.Equal(PromptQueueResumeStatus.Released, (await session.ResumePromptQueueAsync(queueInterrupt, Guid.NewGuid())).Status);

      await nextEntered.Task.WaitAsync(TestTimeout);
      nextRun = Assert.IsType<Guid>((await session.ReadSnapshotAsync()).UnsettledExecutionId);
      Assert.NotEqual(run, nextRun);
      Assert.Single(client.LastRequest, message => message.Role == ChatRole.User && message.Text == queued.Text);
    } finally {
      releaseFirst.TrySetResult();
      releaseNext.TrySetResult();
    }

    await AssertExecutionOutcomeAsync(session, nextRun, ExecutionOutcome.Completed);
    Assert.Equal(new PromptQueueReceipt(session.Id, queued, PromptQueueStatus.Dispatched),
        await session.ReadPromptQueueReceiptAsync(queued.SubmissionId));
    await AssertPromptQueueAsync(session, held: false, []);
    Assert.Equal(2, client.Calls);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task RecoveredQueueWaitsForContinueOrEndAndDispatchesInOrder(bool resume) {
    var entered = Signal();
    var releaseProvider = Signal();
    using var database = new TemporaryDatabase();
    var initial = new UserMessageSubmission(Guid.NewGuid(), 0, "Interrupt this run", TestLlmSelection.Default);
    UserMessageSubmission[] prompts = MakePrompts();
    Guid sessionId, interruptedRun;
    using (var store = TestStore.Open(database)) {
      using var client = new ScriptedChatClient(token => Paused(entered, releaseProvider, token));
      await using var manager = new SessionManager(store, _ => new PrepassTolerantChatClient(client, disposeInner: false));
      PrimarySession session = await manager.CreatePrimaryAsync();
      sessionId = session.Id;
      interruptedRun = Assert.IsType<Guid>((await session.SubmitUserMessageAsync(initial)).ExecutionId);
      await entered.Task.WaitAsync(TestTimeout);
      Assert.Equal(StopStatus.Requested, (await session.RequestStopAsync(interruptedRun, StopAction.Interrupt)).Status);
      await WaitForPauseAsync(session, interruptedRun);
      foreach (UserMessageSubmission prompt in prompts)
        await session.QueuePromptAsync(prompt);
      await AssertPromptQueueAsync(session, held: true, prompts);
      Assert.Equal(1, client.Calls);
    }

    var lastPromptSent = Signal();
    using var resumedClient = new ScriptedChatClient((request, token) => {
      if (request.Messages.Any(message => message.Role == ChatRole.User && message.Text == prompts[^1].Text))
        lastPromptSent.TrySetResult();
      return Complete(token);
    });
    using var reopened = UrdStore.Open(database.Path);
    reopened.RecoverInterruptedExecutions();
    await using var restarted = new SessionManager(reopened,
        _ => new PrepassTolerantChatClient(resumedClient, disposeInner: false));
    await restarted.OpenPromptQueuesAsync(CancellationToken.None).WaitAsync(TestTimeout);
    PrimarySession recovered = await restarted.GetPrimaryAsync(sessionId);
    Assert.Equal(sessionId, recovered.Id);
    SessionSnapshot paused = await recovered.ReadSnapshotAsync();
    Assert.Equal(interruptedRun, paused.UnsettledExecutionId);
    Assert.Equal(PauseReason.Interrupted, Assert.Single(paused.Pauses!).Reason);
    await AssertPromptQueueAsync(recovered, held: true, prompts);
    await AssertPromptReceiptsAsync(recovered, prompts, PromptQueueStatus.Queued);
    Assert.Equal(0, resumedClient.Calls);
    Assert.Single(StoredDeliveries.Read(database));

    if (resume) {
      var continuation = new ContinuationSubmission(Guid.NewGuid(), paused.HistoryRevision, interruptedRun,
          TestLlmSelection.Default, ResumePaused: true, ExpectedInterruptId: paused.InterruptId);
      ContinuationReceipt receipt = Assert.IsType<ContinuationReceipt>(await recovered.ContinueAsync(continuation));
      Assert.Equal(interruptedRun, receipt.ExecutionId);
    } else {
      Assert.Equal(StopStatus.Requested, (await recovered.RequestStopAsync(interruptedRun, StopAction.EndPaused,
          expectedInterruptId: paused.InterruptId)).Status);
      await AssertExecutionOutcomeAsync(recovered, interruptedRun, ExecutionOutcome.Cancelled);
      await AssertPromptQueueAsync(recovered, held: true, prompts);
      Guid queueInterrupt = Assert.IsType<Guid>((await recovered.ReadSnapshotAsync()).PromptQueueInterruptId);
      Assert.Equal(PromptQueueResumeStatus.Released, (await recovered.ResumePromptQueueAsync(queueInterrupt, Guid.NewGuid())).Status);
    }

    await lastPromptSent.Task.WaitAsync(TestTimeout);
    UserMessageReceipt last = Assert.IsType<UserMessageReceipt>(
        await recovered.ReadUserMessageReceiptAsync(prompts[^1].SubmissionId));
    Guid dispatchRun = Assert.IsType<Guid>(last.ExecutionId);
    Assert.Equal(resume, dispatchRun == interruptedRun);
    await AssertExecutionOutcomeAsync(recovered, dispatchRun, ExecutionOutcome.Completed);
    await AssertPromptQueueAsync(recovered, held: false, []);

    string[] queuedText = prompts.Select(prompt => prompt.Text).ToArray();
    Assert.Equal(queuedText, resumedClient.LastRequest.Where(message => message.Role == ChatRole.User
        && queuedText.Contains(message.Text)).Select(message => message.Text));
    int callsAfterDispatch = resumedClient.Calls;
    foreach (UserMessageSubmission prompt in prompts) {
      var dispatched = new PromptQueueReceipt(sessionId, prompt, PromptQueueStatus.Dispatched);
      Assert.Equal(dispatched, await recovered.ReadPromptQueueReceiptAsync(prompt.SubmissionId));
      Assert.Equal(dispatched, await recovered.QueuePromptAsync(prompt));
    }
    await Assert.ThrowsAsync<UserMessageConflictException>(() =>
        recovered.QueuePromptAsync(prompts[0] with { Text = "Do not replace a dispatched prompt" }));
    await AssertPromptQueueAsync(recovered, held: false, []);
    await restarted.ShutdownSessionsAsync().WaitAsync(TestTimeout);
    Assert.Equal(callsAfterDispatch, resumedClient.Calls);

    StoredDelivery[] dispatchedInputs = StoredDeliveries.Read(database)
        .Where(delivery => delivery.SubmissionId != initial.SubmissionId).ToArray();
    Assert.Equal(prompts.Select(prompt => prompt.SubmissionId), dispatchedInputs.Select(input => input.SubmissionId));
    Assert.All(dispatchedInputs, input => {
      Assert.NotNull(input.RequestId);
      Assert.Equal(ExecutionOutcome.Completed, input.Outcome);
    });
  }

  [Fact]
  public async Task RestartRevokesPendingResumeWithoutDiscardingItsReceiptOrQueue() {
    var entered = Signal();
    var joining = Signal();
    var releaseProvider = Signal();
    var releaseCleanup = Signal();
    using var database = new TemporaryDatabase();
    UserMessageSubmission queued = MakePrompts(count: 1)[0];
    ContinuationSubmission resume;
    ContinuationReceipt receipt;
    Guid sessionId, run;
    using (UrdStore store = TestStore.Open(database)) {
      using var client = new ScriptedChatClient(token => Paused(entered, releaseProvider, token, joining, releaseCleanup));
      await using var manager = new SessionManager(store, _ => new PrepassTolerantChatClient(client, disposeInner: false));
      PrimarySession session = await manager.CreatePrimaryAsync();
      sessionId = session.Id;
      run = Assert.IsType<Guid>((await session.SubmitUserMessageAsync(
          new(Guid.NewGuid(), 0, "Interrupt before host shutdown", TestLlmSelection.Default))).ExecutionId);
      try {
        await entered.Task.WaitAsync(TestTimeout);
        StopReceipt interrupt = await session.RequestStopAsync(run, StopAction.Interrupt);
        await joining.Task.WaitAsync(TestTimeout);
        await session.QueuePromptAsync(queued);
        resume = new ContinuationSubmission(Guid.NewGuid(), 0, run, TestLlmSelection.Default,
            ResumePaused: true, ExpectedInterruptId: interrupt.InterruptId);
        receipt = Assert.IsType<ContinuationReceipt>(await session.ContinueAsync(resume));
        Assert.Equal(resume.OperationId, (await session.ReadSnapshotAsync()).PendingResumeOperationId);

        // Cancellation abandons only the wait; the manager has already fenced admission.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.ShutdownSessionsAsync(new CancellationToken(canceled: true)));
      } finally {
        releaseCleanup.TrySetResult();
        releaseProvider.TrySetResult();
      }
      await manager.ShutdownSessionsAsync().WaitAsync(TestTimeout);
      Assert.Equal(1, client.Calls);
      Assert.Equal(resume.OperationId, store.Pauses.ReadInterrupt(new(sessionId, run, 0))?.PendingResumeOperationId);
    }

    using var restartedClient = new ScriptedChatClient(Complete);
    using var reopened = UrdStore.Open(database.Path);
    reopened.RecoverInterruptedExecutions();
    await using var restarted = new SessionManager(reopened, _ => new PrepassTolerantChatClient(restartedClient, disposeInner: false));
    await restarted.OpenPromptQueuesAsync(CancellationToken.None).WaitAsync(TestTimeout);
    PrimarySession recovered = await restarted.GetPrimaryAsync(sessionId);
    Assert.Equal(sessionId, recovered.Id);
    SessionSnapshot paused = await recovered.ReadSnapshotAsync();
    Assert.True(paused.CanContinue);
    Assert.Null(paused.PendingResumeOperationId);
    Assert.NotNull(paused.InterruptId);
    Assert.NotEqual(resume.ExpectedInterruptId, paused.InterruptId);
    Assert.Equal(receipt, await recovered.ReadContinuationReceiptAsync(resume.OperationId));
    Assert.Equal(receipt, await recovered.ContinueAsync(resume));
    Assert.Null(await recovered.ContinueAsync(resume with { OperationId = Guid.NewGuid() }));
    await AssertPromptQueueAsync(recovered, held: true, [queued]);
    Assert.Equal(0, restartedClient.Calls);

    Assert.Equal(run, (await recovered.ContinueAsync(resume with { OperationId = Guid.NewGuid(),
        ExpectedInterruptId = paused.InterruptId }))?.ExecutionId);
    await AssertExecutionOutcomeAsync(recovered, run, ExecutionOutcome.Completed);
    await AssertPromptReceiptsAsync(recovered, [queued], PromptQueueStatus.Dispatched);
  }

  [Fact]
  public async Task FailedDispatchKeepsThePromptQueuedAndTheRunPausedUntilRestart() {
    using var database = new TemporaryDatabase();
    using var client = new ScriptedChatClient(Complete);
    Guid sessionId = Guid.NewGuid(), run = Guid.NewGuid();
    var prompts = MakePrompts(2);
    var operation = new SessionOperation(SessionOperationKind.Prompt, prompts[1].SubmissionId);
    using (var store = TestStore.Open(database)) {
      store.Sessions.CreatePrimary(sessionId);
      Assert.True(store.UserMessages.Submit(sessionId, 0, prompts[0], accepting: true, run).NewlyAccepted);
      var cause = new PauseCause(PauseReason.Quota, TestLlmSelection.Default.Connection.Id, "fixture", () => true);
      var wait = store.Pauses.Register(new(sessionId, run, 0), cause, "main");
      var reported = new TaskCompletionSource<PromptDispatchFailure>(TaskCreationOptions.RunContinuationsAsynchronously);
      await using var live = new SessionManager(store, _ => client) {
        DispatchFailed = failure => {
          reported.SetResult(failure);
          throw new IOException("observer failed");
        }
      };
      var session = await live.GetPrimaryAsync(sessionId);
      database.Execute("""
          CREATE TRIGGER fail_dispatch AFTER DELETE ON execution_pauses
          BEGIN SELECT RAISE(ABORT, 'fixture'); END;
          """); // raw-sql: abort after queue admission and generation assignment
      var receipt = await session.QueuePromptAsync(prompts[1]);
      var failure = await reported.Task.WaitAsync(TestTimeout);
      Assert.Equal(DispatchDisposition.FenceSession, failure.Disposition);
      Assert.True((await session.ReadSnapshotAsync()).RequiresRecovery);
      Assert.Equal(receipt, await session.ReadPromptQueueReceiptAsync(operation.Id));
      Assert.True(store.PromptQueue.HasWaiting(sessionId));
      Assert.Null(await session.ReadUserMessageReceiptAsync(operation.Id));
      Assert.Null(store.UserMessages.Operations.ReadExecution(sessionId, operation));
      Assert.Equal(PauseReason.Quota, Assert.Single(store.Pauses.ReadNotices(sessionId)).Reason);
      Assert.False(wait.Resume.Task.IsCompleted);
      Assert.Equal(0, client.Calls);
      database.Execute("DROP TRIGGER fail_dispatch;"); // raw-sql: allow dispatch after reopen
    }

    using var reopened = UrdStore.Open(database.Path);
    reopened.RecoverInterruptedExecutions();
    await using var manager = new SessionManager(reopened, _ => client);
    await manager.OpenPromptQueuesAsync(CancellationToken.None).WaitAsync(TestTimeout);
    var restored = await manager.GetPrimaryAsync(sessionId);
    Assert.Equal(run, await WaitForAdmissionAsync(restored, operation.Id));
    await AssertExecutionOutcomeAsync(restored, run, ExecutionOutcome.Completed);
    Assert.NotNull(reopened.UserMessages.Operations.ReadExecution(sessionId, operation)?.Generation);
    Assert.Empty(reopened.Pauses.ReadNotices(sessionId));
    Assert.Equal(1, client.Calls);
    Assert.Equal(prompts.Select(prompt => prompt.Text),
        client.LastRequest.Where(message => message.Role == ChatRole.User).Select(message => message.Text));
  }

  [Fact]
  public async Task BlockedDiagnosticsDoNotDelayFaultingARegisteredStart() {
    using var database = new TemporaryDatabase();
    using var store = TestStore.Open(database);
    using var client = new ScriptedChatClient(Complete);
    using var release = new ManualResetEventSlim();
    var entered = new TaskCompletionSource<PromptDispatchFailure>(TaskCreationOptions.RunContinuationsAsynchronously);
    var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var manager = new SessionManager(store, _ => client) {
      DispatchFailed = failure => {
        entered.SetResult(failure);
        exited.SetResult(release.Wait(TestTimeout));
      }
    };
    Guid id = Guid.NewGuid(), run = Guid.NewGuid();
    var prompts = MakePrompts(2);
    store.Sessions.CreatePrimary(id);
    store.UserMessages.Submit(id, 0, prompts[0], accepting: true, run);
    var cause = new PauseCause(PauseReason.Quota, TestLlmSelection.Default.Connection.Id, "private-marker", () => true);
    var wait = store.Pauses.Register(new(id, run, 0), cause, "main");
    var session = await manager.GetPrimaryAsync(id);
    database.Execute("""
        CREATE TRIGGER fail_projection AFTER DELETE ON execution_pauses BEGIN
          INSERT INTO execution_pauses (pause_id, primary_session_id, run_id, reason, provider_id, provider_name, purpose)
          VALUES (OLD.pause_id, OLD.primary_session_id, OLD.run_id, OLD.reason, 'private-marker', OLD.provider_name, OLD.purpose);
        END;
        """); // raw-sql: fail pause projection after registration, not admission
    try {
      await session.QueuePromptAsync(prompts[1]);
      var failure = await entered.Task.WaitAsync(TestTimeout);
      Assert.Equal(DispatchDisposition.FaultRegisteredStart, failure.Disposition);
      Assert.Equal(nameof(FormatException), failure.ExceptionType);
      Assert.DoesNotContain("private-marker", System.Text.Json.JsonSerializer.Serialize(failure));
      Assert.True(wait.Resume.Task.IsCompletedSuccessfully);
      await Assert.ThrowsAsync<FormatException>(() => session.WaitForExecutionFinishAsync(run).WaitAsync(TestTimeout));
      Assert.False(exited.Task.IsCompleted);
      Assert.Equal(0, client.Calls);
    } finally {
      release.Set();
      database.Execute("DROP TRIGGER fail_projection; DELETE FROM execution_pauses WHERE provider_id = 'private-marker';");
      Assert.True(await exited.Task.WaitAsync(TestTimeout));
      var shutdown = await Assert.ThrowsAsync<AggregateException>(() => manager.DisposeAsync().AsTask().WaitAsync(TestTimeout));
      Assert.IsType<FormatException>(shutdown.GetBaseException());
    }
  }

  [Fact]
  public async Task StartupDispatchesAdmittedButUnclaimedPromptsInOrder() {
    using var database = new TemporaryDatabase();
    UserMessageSubmission[] prompts = MakePrompts(count: 2);
    Guid sessionId = Guid.NewGuid();
    using (var store = TestStore.Open(database)) {
      store.Sessions.CreatePrimary(sessionId);
      foreach (UserMessageSubmission prompt in prompts)
        store.PromptQueue.Enqueue(sessionId, prompt);
      // Model a process exit after admission committed, before a driver claimed a request.
      var seeded = store.Pauses.Admit(sessionId, ownExecution: false, (transaction, _, _) => {
        UserMessageReceipt? initial = store.PromptQueue.Admit(transaction, sessionId, 0, activeRun: null).First;
        return (initial, initial is not null);
      });
      Guid unclaimedRun = Assert.IsType<Guid>(seeded.Receipt?.ExecutionId);
      Assert.Equal(unclaimedRun, store.PromptQueue.Admit(sessionId, 0, unclaimedRun).First?.ExecutionId);
      StoredDelivery[] unclaimed = StoredDeliveries.Read(database).ToArray();
      Assert.Equal(prompts.Select(prompt => prompt.SubmissionId), unclaimed.Select(input => input.SubmissionId));
      Assert.All(unclaimed, input => Assert.Null(input.RequestId));
    }

    var lastPromptSent = Signal();
    var releaseProvider = Signal();
    using var client = new ScriptedChatClient((request, token) => request.Messages.Any(message =>
        message.Role == ChatRole.User && message.Text == prompts[^1].Text)
        ? Paused(lastPromptSent, releaseProvider, token) : Complete(token));
    using var reopened = UrdStore.Open(database.Path);
    reopened.RecoverInterruptedExecutions();
    await using var manager = new SessionManager(reopened,
        _ => new PrepassTolerantChatClient(client, disposeInner: false));
    PrimarySession recovered = await manager.GetPrimaryAsync(sessionId);
    Assert.Equal(sessionId, recovered.Id);
    await AssertPromptQueueAsync(recovered, held: false, prompts);
    Guid run;
    try {
      await manager.OpenPromptQueuesAsync(CancellationToken.None).WaitAsync(TestTimeout);
      await lastPromptSent.Task.WaitAsync(TestTimeout);
      run = Assert.IsType<Guid>((await recovered.ReadSnapshotAsync()).UnsettledExecutionId);
    } finally {
      releaseProvider.TrySetResult();
    }

    await AssertExecutionOutcomeAsync(recovered, run, ExecutionOutcome.Completed);
    await AssertPromptQueueAsync(recovered, held: false, []);
    await AssertPromptReceiptsAsync(recovered, prompts, PromptQueueStatus.Dispatched);
    Assert.Equal(prompts.Select(prompt => prompt.Text),
        client.LastRequest.Where(message => message.Role == ChatRole.User).Select(message => message.Text));
    Assert.Equal(prompts.Select(prompt => prompt.SubmissionId), StoredDeliveries.Read(database)
        .Where(input => input.RequestId is not null).Select(input => input.SubmissionId));
  }

  private static async Task AssertPromptReceiptsAsync(PrimarySession session,
      IEnumerable<UserMessageSubmission> prompts, PromptQueueStatus status) {
    foreach (UserMessageSubmission prompt in prompts)
      Assert.Equal(new PromptQueueReceipt(session.Id, prompt, status),
          await session.ReadPromptQueueReceiptAsync(prompt.SubmissionId).WaitAsync(TestTimeout));
  }

  private static async Task<Guid> WaitForAdmissionAsync(PrimarySession session, Guid submissionId) {
    using var deadline = new CancellationTokenSource(TestTimeout);
    while (true) {
      if (await session.ReadUserMessageReceiptAsync(submissionId, deadline.Token) is { } receipt)
        return Assert.IsType<Guid>(receipt.ExecutionId);
      await Task.Delay(TimeSpan.FromMilliseconds(10), deadline.Token);
    }
  }

  private static UserMessageSubmission[] MakePrompts(int count = 10) => Enumerable.Range(1, count)
      .Select(index => new UserMessageSubmission(Guid.NewGuid(), 0, $"Queued prompt {index}", TestLlmSelection.Default))
      .ToArray();
}
