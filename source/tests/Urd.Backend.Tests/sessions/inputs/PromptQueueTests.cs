using Microsoft.Extensions.AI;
using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Xunit;
using static Urd.Backend.Tests.Support.ScriptedResponses;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Sessions;

public sealed class PromptQueueTests {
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
      await AssertQueueAsync(session, held: true, prompts);
      Assert.False(draining.IsCompleted);
      Assert.Single(StoredDeliveries.Read(fixture.Database));
      Assert.Equal(1, client.Calls);
    } finally {
      releaseCleanup.TrySetResult();
      releaseProvider.TrySetResult();
    }

    await WaitForPauseAsync(session, run, draining);
    await AssertQueueAsync(session, held: true, prompts);
    Assert.Equal(1, client.Calls);
    Assert.Single(StoredDeliveries.Read(fixture.Database));

    UserMessageSubmission removed = prompts[3];
    await session.ClearPromptQueueAsync(removed.SubmissionId);
    await AssertQueueAsync(session, held: true, prompts.Where(prompt => prompt != removed));
    var removedReceipt = new PromptQueueReceipt(session.Id, removed, PromptQueueStatus.Removed);
    Assert.Equal(removedReceipt, await session.ReadPromptQueueReceiptAsync(removed.SubmissionId));
    Assert.Equal(removedReceipt, await session.QueuePromptAsync(removed));
    await Assert.ThrowsAsync<UserMessageConflictException>(() =>
        session.QueuePromptAsync(removed with { Text = "Stale retry with changed text" }));

    await session.ClearPromptQueueAsync();
    await AssertQueueAsync(session, held: true, []);
    foreach (UserMessageSubmission prompt in prompts)
      Assert.Equal(new PromptQueueReceipt(session.Id, prompt, PromptQueueStatus.Removed),
          await session.ReadPromptQueueReceiptAsync(prompt.SubmissionId));
    Assert.Empty((await session.ReadNotSentInputsAsync()).Inputs);
    Assert.Single(StoredDeliveries.Read(fixture.Database));
    Assert.Equal(1, client.Calls);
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
      await AssertQueueAsync(session, held: false, prompts[1..]);

      await session.ClearPromptQueueAsync(prompts[0].SubmissionId);
      await AssertQueueAsync(session, held: false, prompts[1..]);
      await session.ClearPromptQueueAsync(prompts[1].SubmissionId);
      await AssertQueueAsync(session, held: false, prompts[2..]);
      await session.ClearPromptQueueAsync();
      await AssertQueueAsync(session, held: false, []);
      Assert.False((await session.ReadSnapshotAsync()).StopRequested);
      Assert.Equal(new PromptQueueReceipt(session.Id, prompts[0], PromptQueueStatus.Dispatched),
          await session.ReadPromptQueueReceiptAsync(prompts[0].SubmissionId));
      foreach (UserMessageSubmission prompt in prompts[1..])
        Assert.Equal(new PromptQueueReceipt(session.Id, prompt, PromptQueueStatus.Removed),
            await session.ReadPromptQueueReceiptAsync(prompt.SubmissionId));
    } finally {
      releaseProvider.TrySetResult();
    }

    Assert.Equal(ExecutionOutcome.Completed,
        (await session.WaitForExecutionFinishAsync(run).WaitAsync(TestTimeout)).Outcome);
    Assert.Equal(prompts[0].Text, Assert.Single(Assert.Single(client.Requests), message => message.Role == ChatRole.User).Text);
    Assert.Empty((await session.ReadNotSentInputsAsync()).Inputs);
  }

  [Fact]
  public async Task EndingAnInterruptReleasesAnAlreadyAdmittedButUnclaimedPrompt() {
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
      await WaitForPauseAsync(session, run);
      await AssertQueueAsync(session, held: true, [queued]);
      Assert.Equal(1, client.Calls);
      Assert.Equal(StopStatus.Requested, (await session.RequestStopAsync(run, StopAction.EndPaused)).Status);
      Assert.Equal(ExecutionOutcome.Cancelled,
          (await session.WaitForExecutionFinishAsync(run).WaitAsync(TestTimeout)).Outcome);

      await nextEntered.Task.WaitAsync(TestTimeout);
      nextRun = Assert.IsType<Guid>((await session.ReadSnapshotAsync()).UnsettledExecutionId);
      Assert.NotEqual(run, nextRun);
      Assert.Single(client.LastRequest, message => message.Role == ChatRole.User && message.Text == queued.Text);
    } finally {
      releaseFirst.TrySetResult();
      releaseNext.TrySetResult();
    }

    Assert.Equal(ExecutionOutcome.Completed,
        (await session.WaitForExecutionFinishAsync(nextRun).WaitAsync(TestTimeout)).Outcome);
    Assert.Equal(new PromptQueueReceipt(session.Id, queued, PromptQueueStatus.Dispatched),
        await session.ReadPromptQueueReceiptAsync(queued.SubmissionId));
    await AssertQueueAsync(session, held: false, []);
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
    using (var store = UrdStore.Open(database.Path)) {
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
      await AssertQueueAsync(session, held: true, prompts);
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
    SessionSnapshot paused = await recovered.ReadSnapshotAsync();
    Assert.Equal(interruptedRun, paused.UnsettledExecutionId);
    Assert.Equal(PauseReason.Interrupted, Assert.Single(paused.Pauses!).Reason);
    await AssertQueueAsync(recovered, held: true, prompts);
    foreach (UserMessageSubmission prompt in prompts)
      Assert.Equal(new PromptQueueReceipt(sessionId, prompt, PromptQueueStatus.Queued),
          await recovered.ReadPromptQueueReceiptAsync(prompt.SubmissionId));
    Assert.Equal(0, resumedClient.Calls);
    Assert.Single(StoredDeliveries.Read(database));

    if (resume) {
      var continuation = new ContinuationSubmission(Guid.NewGuid(), paused.HistoryRevision, interruptedRun,
          TestLlmSelection.Default, ResumePaused: true);
      ContinuationReceipt receipt = Assert.IsType<ContinuationReceipt>(await recovered.ContinueAsync(continuation));
      Assert.Equal(interruptedRun, receipt.ExecutionId);
    } else {
      Assert.Equal(StopStatus.Requested, (await recovered.RequestStopAsync(interruptedRun, StopAction.EndPaused)).Status);
      Assert.Equal(ExecutionOutcome.Cancelled,
          (await recovered.WaitForExecutionFinishAsync(interruptedRun).WaitAsync(TestTimeout)).Outcome);
    }

    await lastPromptSent.Task.WaitAsync(TestTimeout);
    UserMessageReceipt last = Assert.IsType<UserMessageReceipt>(
        await recovered.ReadUserMessageReceiptAsync(prompts[^1].SubmissionId));
    Guid dispatchRun = Assert.IsType<Guid>(last.ExecutionId);
    Assert.Equal(resume, dispatchRun == interruptedRun);
    Assert.Equal(ExecutionOutcome.Completed,
        (await recovered.WaitForExecutionFinishAsync(dispatchRun).WaitAsync(TestTimeout)).Outcome);
    await AssertQueueAsync(recovered, held: false, []);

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
    await AssertQueueAsync(recovered, held: false, []);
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
  public async Task StartupDispatchesAdmittedButUnclaimedPromptsInOrder() {
    using var database = new TemporaryDatabase();
    UserMessageSubmission[] prompts = MakePrompts(count: 2);
    Guid sessionId = Guid.NewGuid();
    using (var store = UrdStore.Open(database.Path)) {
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
    await AssertQueueAsync(recovered, held: false, prompts);
    Guid run;
    try {
      await manager.OpenPromptQueuesAsync(CancellationToken.None).WaitAsync(TestTimeout);
      await lastPromptSent.Task.WaitAsync(TestTimeout);
      run = Assert.IsType<Guid>((await recovered.ReadSnapshotAsync()).UnsettledExecutionId);
    } finally {
      releaseProvider.TrySetResult();
    }

    Assert.Equal(ExecutionOutcome.Completed,
        (await recovered.WaitForExecutionFinishAsync(run).WaitAsync(TestTimeout)).Outcome);
    await AssertQueueAsync(recovered, held: false, []);
    foreach (UserMessageSubmission prompt in prompts)
      Assert.Equal(new PromptQueueReceipt(sessionId, prompt, PromptQueueStatus.Dispatched),
          await recovered.ReadPromptQueueReceiptAsync(prompt.SubmissionId));
    Assert.Equal(prompts.Select(prompt => prompt.Text),
        client.LastRequest.Where(message => message.Role == ChatRole.User).Select(message => message.Text));
    Assert.Equal(prompts.Select(prompt => prompt.SubmissionId), StoredDeliveries.Read(database)
        .Where(input => input.RequestId is not null).Select(input => input.SubmissionId));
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

  private static async Task AssertQueueAsync(PrimarySession session, bool held, IEnumerable<UserMessageSubmission> expected) {
    PromptQueueView view = await session.ReadPromptQueueAsync().WaitAsync(TestTimeout);
    Assert.Equal(session.Id, view.SessionId);
    Assert.Equal(held, view.Held);
    Assert.Equal(expected, view.Entries.Select(entry => entry.Submission));
  }
}
