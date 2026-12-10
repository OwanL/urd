using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Xunit;
using static Urd.Backend.Tests.Support.ScriptedResponses;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Sessions;

// Manager shutdown fences admission, joins owned work and preserves failures and borrowed resources.
public sealed class SessionShutdownTests {
  [Fact]
  public async Task ShutdownFencesBothHandlesBeforeCancellingAndJoinsReentrantCallbacksAndWaiters() {
    var database = new TemporaryDatabase();
    UrdStore store = UrdStore.Open(database.Path);
    PrimarySession[] sessions = [];
    SessionManager manager = null!;
    var entered = new[] { Signal(), Signal() };
    var cleanupEntered = new[] { Signal(), Signal() };
    var cleanupFinished = new[] { Signal(), Signal() };
    var cleanupRelease = Signal();
    var callbackRelease = Signal();
    var llmTokens = new CancellationToken[2];
    var observations = Enumerable.Range(0, 2)
        .Select(_ => new TaskCompletionSource<CallbackObservation>(TaskCreationOptions.RunContinuationsAsynchronously))
        .ToArray();
    int request = 0;
    async IAsyncEnumerable<ChatResponseUpdate> Response([EnumeratorCancellation] CancellationToken token) {
      int index = Interlocked.Increment(ref request) - 1;
      llmTokens[index] = token;
      using CancellationTokenRegistration registration = token.Register(() => {
        try {
          PrimarySession other = sessions[1 - index];
          SessionSnapshot snapshot = other.ReadSnapshotAsync().WaitAsync(TestTimeout).GetAwaiter().GetResult();
          var submission = new UserMessageSubmission(Guid.NewGuid(), 0, "callback reentry", TestLlmSelection.Default);
          UserMessageReceipt refusal = other.SubmitUserMessageAsync(submission).WaitAsync(TestTimeout).GetAwaiter().GetResult();
          Exception? getFailure = null;
          try {
            manager.GetPrimaryAsync(other.Id).WaitAsync(TestTimeout).GetAwaiter().GetResult();
          } catch (Exception failure) {
            getFailure = failure;
          }

          observations[index].TrySetResult(new(snapshot, refusal, getFailure));
          callbackRelease.Task.WaitAsync(TestTimeout).GetAwaiter().GetResult();
        } catch (Exception failure) {
          observations[index].TrySetException(failure);
          throw;
        }
      });

      try {
        yield return Text($"run {index}");
        entered[index].TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
      } finally {
        cleanupEntered[index].TrySetResult();
        await cleanupRelease.Task;
        cleanupFinished[index].TrySetResult();
      }
    }

    var client = new ScriptedChatClient(token => Response(token));
    var ownedExecutions = new List<(PrimarySession Session, Guid ExecutionId)>();
    try {
      manager = new SessionManager(store, _ => client);
      sessions = [await manager.CreatePrimaryAsync(), await manager.CreatePrimaryAsync()];
      for (int index = 0; index < sessions.Length; index++) {
        UserMessageReceipt receipt = await sessions[index].SubmitUserMessageAsync(
            new UserMessageSubmission(Guid.NewGuid(), 0, $"active {index}", TestLlmSelection.Default));
        ownedExecutions.Add((sessions[index], Assert.IsType<Guid>(receipt.ExecutionId)));
        await entered[index].Task.WaitAsync(TestTimeout);
      }

      using var waitCancellation = new CancellationTokenSource();
      Task firstWait = manager.ShutdownSessionsAsync(waitCancellation.Token);
      await Task.WhenAll(cleanupEntered.Select(signal => signal.Task)).WaitAsync(TestTimeout);
      CallbackObservation[] callbackResults = await Task.WhenAll(observations.Select(observation =>
          observation.Task)).WaitAsync(TestTimeout);
      Assert.All(callbackResults, result => {
        Assert.True(result.Snapshot.AdmissionFenced);
        Assert.Equal(MessageAcceptance.Refused, result.Refusal.Acceptance);
        Assert.Equal(MessageRefusalReason.Stopping, result.Refusal.RefusalReason);
        Assert.IsType<InvalidOperationException>(result.ManagerGetFailure);
      });
      Assert.All(llmTokens, token => Assert.True(token.IsCancellationRequested));
      SessionSnapshot[] snapshots = await Task.WhenAll(sessions.Select(session =>
          session.ReadSnapshotAsync().WaitAsync(TestTimeout))).WaitAsync(TestTimeout);
      Assert.All(snapshots, snapshot => Assert.True(snapshot.AdmissionFenced));
      for (int index = 0; index < callbackResults.Length; index++)
        Assert.Equal(callbackResults[index].Refusal,
            await sessions[1 - index].ReadUserMessageReceiptAsync(callbackResults[index].Refusal.Submission.SubmissionId)
                .WaitAsync(TestTimeout));
      Assert.False(firstWait.IsCompleted);

      await waitCancellation.CancelAsync();
      await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstWait.WaitAsync(TestTimeout));
      Task secondWait = manager.ShutdownSessionsAsync();
      Assert.False(secondWait.IsCompleted);
      cleanupRelease.TrySetResult();
      await Task.WhenAll(cleanupFinished.Select(signal => signal.Task)).WaitAsync(TestTimeout);
      Assert.False(secondWait.IsCompleted);
      callbackRelease.TrySetResult();
      await secondWait.WaitAsync(TestTimeout);
      SessionSnapshot[] paused = await Task.WhenAll(ownedExecutions.Select(execution =>
          WaitForPauseAsync(execution.Session, execution.ExecutionId)));
      Assert.All(paused, snapshot => Assert.False(snapshot.CanContinue));
      Assert.Equal(2, client.Calls);
      Assert.Equal(0, client.DisposeCalls);
    } finally {
      cleanupRelease.TrySetResult();
      callbackRelease.TrySetResult();
      if (manager is not null)
        await JoinOwnedExecutionsAsync(manager, ownedExecutions.ToArray());
      store.Dispose();
      client.Dispose();
      database.Dispose();
    }
  }

  [Fact]
  public async Task ShutdownFencesLaterChildAdmissionAndIncludesAnAlreadyReservedChild() {
    var providerEntered = Signal();
    var releaseProvider = Signal();
    var reserved = Signal();
    var publish = Signal();
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    using var client = new ScriptedChatClient(token => Paused(providerEntered, releaseProvider, token));
    var manager = new SessionManager(store, _ => client);
    PrimarySession primary = await manager.CreatePrimaryAsync();
    Task<SubagentSession?>? admission = null;
    try {
      var receipt = await primary.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, "delegate", TestLlmSelection.Default));
      Guid execution = Assert.IsType<Guid>(receipt.ExecutionId);
      await providerEntered.Task.WaitAsync(TestTimeout);
      var owner = new ExecutionIdentity(primary.Id, execution, receipt.Submission.ExpectedHistoryRevision);
      admission = manager.Registry.WithChildAdmissionAsync<SubagentSession>(owner, async () => {
        reserved.TrySetResult();
        await publish.Task;
        SessionRecord record = store.Sessions.CreateSubagent(Guid.NewGuid(), primary.Id, "reserved");
        var child = new SubagentSession(record, store, _ => throw new InvalidOperationException("Must not run."));
        await manager.Registry.RegisterChildAsync(child, owner.ExecutionId);
        return child;
      }, CancellationToken.None);
      await reserved.Task.WaitAsync(TestTimeout);

      using var waitCancellation = new CancellationTokenSource();
      Task firstWait = manager.ShutdownSessionsAsync(waitCancellation.Token);
      Assert.Null(await manager.Registry.WithChildAdmissionAsync<SubagentSession>(owner,
          () => throw new InvalidOperationException("The shutdown fence allowed late admission."), CancellationToken.None)
          .WaitAsync(TestTimeout));
      await waitCancellation.CancelAsync();
      await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstWait.WaitAsync(TestTimeout));
      Task shutdown = manager.ShutdownSessionsAsync();
      Assert.False(shutdown.IsCompleted);

      publish.TrySetResult();
      var admitted = Assert.IsType<SubagentSession>(await admission.WaitAsync(TestTimeout));
      await shutdown.WaitAsync(TestTimeout);
      using (await admitted.LockAsync())
        Assert.False(admitted.IsAcceptingWork);
    } finally {
      publish.TrySetResult();
      releaseProvider.TrySetResult();
      try {
        if (admission is not null)
          await admission.WaitAsync(TestTimeout);
      } finally {
        await manager.ShutdownSessionsAsync().WaitAsync(TestTimeout);
      }
    }
  }

  [Fact]
  public async Task ShutdownFenceRefusesQueuedInputOnRetainedHandleBeforeLocalFence() {
    var first = Signal();
    var second = Signal();
    var pending = Signal();
    int calls = 0;
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    using var client = new ScriptedChatClient(token => Paused(
        Interlocked.Increment(ref calls) == 1 ? first : second, pending, token));
    await using var manager = new SessionManager(store, _ => client);
    PrimarySession session = await manager.CreatePrimaryAsync();
    var original = new UserMessageSubmission(Guid.NewGuid(), 0, "retained", TestLlmSelection.Default);
    UserMessageReceipt originalReceipt = await session.SubmitUserMessageAsync(original);
    Guid run = Assert.IsType<Guid>(originalReceipt.ExecutionId);
    await first.Task.WaitAsync(TestTimeout);
    await session.RequestStopAsync(run);
    SessionSnapshot firstPause = await WaitForPauseAsync(session, run);

    var resume = new ContinuationSubmission(Guid.NewGuid(), 0, run, TestLlmSelection.Default,
        ResumePaused: true, ExpectedInterruptId: firstPause.InterruptId);
    ContinuationReceipt receipt = Assert.IsType<ContinuationReceipt>(await session.ContinueAsync(resume));
    await second.Task.WaitAsync(TestTimeout);
    await session.RequestStopAsync(run);
    await WaitForPauseAsync(session, run);

    Task<UserMessageReceipt> freshSend, replaySend;
    Task<ContinuationReceipt?> freshContinue, replayContinue;
    Task shutdown;
    using (await session.LockAsync()) {
      // Queue these ahead of shutdown's local session fence, but let shutdown publish
      // its manager fence before the queued requests can make their admission decision.
      freshContinue = session.ContinueAsync(resume with { OperationId = Guid.NewGuid() });
      freshSend = session.SubmitUserMessageAsync(original with { SubmissionId = Guid.NewGuid() });
      replayContinue = session.ContinueAsync(resume);
      replaySend = session.SubmitUserMessageAsync(original);
      shutdown = manager.ShutdownSessionsAsync();
      await Assert.ThrowsAsync<InvalidOperationException>(() => manager.GetPrimaryAsync(session.Id));
    }

    Assert.Null(await freshContinue.WaitAsync(TestTimeout));
    UserMessageReceipt refused = await freshSend.WaitAsync(TestTimeout);
    Assert.Equal(MessageRefusalReason.Stopping, refused.RefusalReason);
    Assert.Equal(refused, await session.ReadUserMessageReceiptAsync(refused.Submission.SubmissionId));
    Assert.Equal(receipt, await replayContinue.WaitAsync(TestTimeout));
    Assert.Equal(originalReceipt, await replaySend.WaitAsync(TestTimeout));
    await shutdown.WaitAsync(TestTimeout);
    SessionSnapshot paused = await session.ReadSnapshotAsync();
    Assert.Equal(run, paused.UnsettledExecutionId);
    Assert.Equal(PauseReason.Interrupted, Assert.Single(paused.Pauses!).Reason);
    Assert.Equal(2, client.Calls);
  }

  [Fact]
  public async Task FaultedInterruptCannotResumeAfterShutdownAndRecovery() {
    const string failureMessage = "fixture interrupt cancellation callback failed";
    var entered = Signal();
    var releaseCallback = Signal();
    using var database = new TemporaryDatabase();
    using var client = new ScriptedChatClient(Response);
    Guid sessionId, run;
    ContinuationReceipt receipt;
    using (var store = UrdStore.Open(database.Path)) {
      var manager = new SessionManager(store, _ => client);
      PrimarySession session = await manager.CreatePrimaryAsync();
      sessionId = session.Id;
      run = Assert.IsType<Guid>((await session.SubmitUserMessageAsync(
          new(Guid.NewGuid(), 0, "interrupt with fault", TestLlmSelection.Default))).ExecutionId);
      try {
        await entered.Task.WaitAsync(TestTimeout);
        StopReceipt stop = await session.RequestStopAsync(run, StopAction.Interrupt);
        Assert.Equal(StopStatus.Requested, stop.Status);
        Assert.Equal(PauseReason.Interrupted, Assert.Single((await session.ReadSnapshotAsync()).Pauses!).Reason);
        var resume = new ContinuationSubmission(Guid.NewGuid(), 0, run, TestLlmSelection.Default,
            ResumePaused: true, ExpectedInterruptId: stop.InterruptId);
        receipt = Assert.IsType<ContinuationReceipt>(await session.ContinueAsync(resume));
        Assert.Equal(receipt.OperationId, (await session.ReadSnapshotAsync()).PendingResumeOperationId);
        releaseCallback.TrySetResult();
        Exception fault = await ExpectFailureAsync(session.WaitForExecutionFinishAsync(run));
        Assert.Contains(failureMessage, fault.ToString(), StringComparison.Ordinal);
        Assert.Equal(StopStatus.Unavailable, (await session.RequestStopAsync(run)).Status);
        SessionSnapshot faulted = await session.ReadSnapshotAsync();
        Assert.Equal(run, faulted.UnsettledExecutionId);
        Assert.True(faulted.RequiresRecovery);
        Assert.False(faulted.CanContinue);
        Assert.Null(faulted.Pauses);
        Assert.Null(faulted.PendingResumeOperationId);
        Assert.Equal(receipt, await session.ReadContinuationReceiptAsync(receipt.OperationId));
      } finally {
        releaseCallback.TrySetResult();
        Exception shutdownFault = await ExpectFailureAsync(manager.ShutdownSessionsAsync());
        Assert.Contains(failureMessage, shutdownFault.ToString(), StringComparison.Ordinal);
      }
    }

    using var reopened = UrdStore.Open(database.Path);
    reopened.RecoverInterruptedExecutions();
    await using var restarted = new SessionManager(reopened, _ => client);
    PrimarySession reopenedSession = await restarted.GetPrimaryAsync(sessionId);
    Assert.Equal(receipt, await reopenedSession.ReadContinuationReceiptAsync(receipt.OperationId));
    SessionSnapshot recovered = await reopenedSession.ReadSnapshotAsync();
    Assert.Null(recovered.UnsettledExecutionId);
    Assert.Null(recovered.Pauses);
    Assert.Equal(run, recovered.LastSettlement!.ExecutionId);
    Assert.Equal(ExecutionOutcome.Failed, recovered.LastSettlement.Outcome);
    Assert.Equal(1, client.Calls);

    async IAsyncEnumerable<ChatResponseUpdate> Response([EnumeratorCancellation] CancellationToken token) {
      // Keep registration alive until the driver joins it. Disposing it from the iterator
      // would incorrectly make provider cleanup depend on the test's callback barrier.
      token.Register(() => {
        releaseCallback.Task.WaitAsync(TestTimeout).GetAwaiter().GetResult();
        throw new InvalidOperationException(failureMessage);
      });
      yield return Text("working");
      entered.TrySetResult();
      await Task.Delay(Timeout.InfiniteTimeSpan, token);
    }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task InterruptPersistenceFailuresStillCancelAndDrainEverySessionAndRemainSticky(bool failEveryInterrupt) {
    var database = new TemporaryDatabase();
    UrdStore store = UrdStore.Open(database.Path);
    var entered = new[] { Signal(), Signal() };
    var cleanupEntered = new[] { Signal(), Signal() };
    var cleanupRelease = new[] { Signal(), Signal() };
    var llmTokens = new CancellationToken[2];
    int request = 0;
    var client = new ScriptedChatClient(token => {
      int index = Interlocked.Increment(ref request) - 1;
      return CancellationGatedResponse(index, entered[index], cleanupEntered[index], cleanupRelease[index].Task,
          llmTokens, token);
    });
    var manager = new SessionManager(store, _ => client);
    var ownedExecutions = new List<(PrimarySession Session, Guid ExecutionId)>();
    try {
      PrimarySession[] sessions = [await manager.CreatePrimaryAsync(), await manager.CreatePrimaryAsync()];
      for (int index = 0; index < sessions.Length; index++) {
        UserMessageReceipt receipt = await sessions[index].SubmitUserMessageAsync(
            new UserMessageSubmission(Guid.NewGuid(), 0, $"active {index}", TestLlmSelection.Default));
        ownedExecutions.Add((sessions[index], Assert.IsType<Guid>(receipt.ExecutionId)));
        await entered[index].Task.WaitAsync(TestTimeout);
      }

      Guid rejectedInterruptExecution = ownedExecutions[0].ExecutionId;
      database.Execute($"""
        CREATE TRIGGER reject_interrupts BEFORE INSERT ON execution_pauses
        BEGIN
          SELECT CASE
            WHEN NEW.run_id = '{rejectedInterruptExecution:D}' THEN RAISE(ABORT, 'Injected first interrupt failure')
            WHEN {(failEveryInterrupt ? 1 : 0)} = 1 THEN RAISE(ABORT, 'Injected second interrupt failure')
          END;
        END;
        """);

      Task shutdown = manager.ShutdownSessionsAsync();
      await Task.WhenAll(cleanupEntered.Select(signal => signal.Task)).WaitAsync(TestTimeout);
      Assert.All(llmTokens, token => Assert.True(token.IsCancellationRequested));
      Assert.False(shutdown.IsCompleted);
      Assert.Null((await sessions[0].ReadSnapshotAsync()).Pauses);
      SessionSnapshot second = await sessions[1].ReadSnapshotAsync();
      Assert.Equal(!failEveryInterrupt, second.Pauses is { Count: 1 });

      cleanupRelease[1].TrySetResult();
      if (failEveryInterrupt)
        Assert.Equal(ExecutionOutcome.Cancelled, (await sessions[1]
            .WaitForExecutionFinishAsync(ownedExecutions[1].ExecutionId).WaitAsync(TestTimeout)).Outcome);
      else
        await WaitForPauseAsync(sessions[1], ownedExecutions[1].ExecutionId);
      Assert.False(shutdown.IsCompleted);

      database.Execute("DROP TRIGGER reject_interrupts;");
      cleanupRelease[0].TrySetResult();
      Exception failure = await ExpectFailureAsync(shutdown);
      Exception repeatedFailure = await ExpectFailureAsync(manager.ShutdownSessionsAsync());
      foreach (Exception observed in new[] { failure, repeatedFailure }) {
        SqliteException[] failures = FlattenFailures(observed).OfType<SqliteException>().ToArray();
        Assert.Equal(failEveryInterrupt ? 2 : 1, failures.Length);
        Assert.All(failures, error => Assert.Equal(19, error.SqliteErrorCode));
        Assert.Contains(failures, error => error.Message.Contains("Injected first interrupt failure", StringComparison.Ordinal));
        if (failEveryInterrupt)
          Assert.Contains(failures, error => error.Message.Contains("Injected second interrupt failure", StringComparison.Ordinal));
      }
      Assert.Equal(ExecutionOutcome.Cancelled, (await sessions[0]
          .WaitForExecutionFinishAsync(rejectedInterruptExecution).WaitAsync(TestTimeout)).Outcome);
      Assert.Equal(0, client.DisposeCalls);
    } finally {
      foreach (TaskCompletionSource release in cleanupRelease)
        release.TrySetResult();
      database.Execute("DROP TRIGGER IF EXISTS reject_interrupts;");
      await JoinOwnedExecutionsAsync(manager, ownedExecutions.ToArray());
      store.Dispose();
      client.Dispose();
      database.Dispose();
    }
  }

  private static async IAsyncEnumerable<ChatResponseUpdate> CancellationGatedResponse(
      int index, TaskCompletionSource entered, TaskCompletionSource cleanupEntered, Task cleanupRelease,
      CancellationToken[] llmTokens, [EnumeratorCancellation] CancellationToken token) {
    llmTokens[index] = token;
    try {
      yield return Text($"active {index}");
      entered.TrySetResult();
      await Task.Delay(Timeout.InfiniteTimeSpan, token);
    } finally {
      cleanupEntered.TrySetResult();
      await cleanupRelease;
    }
  }

  private static async Task<Exception> ExpectFailureAsync(Task operation) =>
      await Assert.ThrowsAnyAsync<Exception>(() => operation.WaitAsync(TestTimeout));

  private static IEnumerable<Exception> FlattenFailures(Exception failure) {
    if (failure is AggregateException aggregate)
      return aggregate.Flatten().InnerExceptions.SelectMany(FlattenFailures);

    if (failure.InnerException is { } inner)
      return FlattenFailures(inner);

    return [failure];
  }

  private static async Task JoinOwnedExecutionsAsync(SessionManager manager,
      params (PrimarySession Session, Guid ExecutionId)[] executions) {
    try {
      await manager.ShutdownSessionsAsync().WaitAsync(TestTimeout);
    } catch (Exception failure) when (IsInjectedStoreFailure(failure)) {
      // Join each controlled run below; a failed shutdown alone is not a disposal barrier.
    }

    await Task.WhenAll(executions.Select(async execution => {
      try {
        await execution.Session.WaitForExecutionFinishAsync(execution.ExecutionId).WaitAsync(TestTimeout);
      } catch (Exception failure) when (failure is OperationCanceledException || IsInjectedStoreFailure(failure)) {
        // The session has joined its driver before reporting a pause or a saved-write failure.
      }
    })).WaitAsync(TestTimeout);
  }

  private static bool IsInjectedStoreFailure(Exception failure) => FlattenFailures(failure)
      .Any(error => error is SqliteException { SqliteErrorCode: 19 } &&
          error.Message.Contains("Injected", StringComparison.Ordinal));

  private sealed record CallbackObservation(
      SessionSnapshot Snapshot, UserMessageReceipt Refusal, Exception? ManagerGetFailure);
}
