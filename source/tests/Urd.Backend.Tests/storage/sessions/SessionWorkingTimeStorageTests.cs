using Urd.Backend.Tests.Support;
using Urd.Core.Compaction;
using Urd.Core.Execution;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Xunit;

namespace Urd.Backend.Tests.Storage;

public sealed class SessionWorkingTimeStorageTests {
  [Fact]
  public void SettledRunsAccumulateOnceAndIdleTimeDoesNotAccrue() {
    using var database = new TemporaryDatabase();
    Guid session;
    long completed;
    using (UrdStore store = TestStore.Open(database)) {
      session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
      var first = new UserMessageSubmission(Guid.NewGuid(), 0, "first", TestLlmSelection.Default);
      Guid firstRun = store.UserMessages.Submit(session, 0, first, true, Guid.NewGuid()).Receipt.ExecutionId!.Value;
      SetWorkingStart(database, firstRun, new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero));
      DateTimeOffset startedAt = store.Snapshots.ReadPersisted(session).WorkingTime!.StartedAt!.Value;

      var retry = store.UserMessages.Submit(session, 0, first, true, Guid.NewGuid());
      Assert.False(retry.NewlyAccepted);
      Assert.Equal(startedAt, store.Snapshots.ReadPersisted(session).WorkingTime!.StartedAt!.Value);
      SessionExecutionResult firstSettlement = StopAndSettle(store, session, firstRun);
      completed = store.Snapshots.ReadPersisted(session).WorkingTime!.CompletedMilliseconds;
      Assert.True(completed > 0);
      Assert.Equal(firstSettlement, store.SessionExecutions.TryFinish(session, firstRun, ExecutionOutcome.Cancelled)!);
      long firstCompleted = completed;
      Assert.Equal(firstCompleted, store.Snapshots.ReadPersisted(session).WorkingTime!.CompletedMilliseconds);
      Assert.Equal(firstCompleted, StoredExecutions.ReadWorkingMilliseconds(database, firstRun));

      Guid secondRun = store.UserMessages.Submit(session, 0,
          new(Guid.NewGuid(), 0, "second", TestLlmSelection.Default), true, Guid.NewGuid()).Receipt.ExecutionId!.Value;
      SetWorkingStart(database, secondRun, new DateTimeOffset(2001, 1, 1, 0, 0, 0, TimeSpan.Zero));
      StopAndSettle(store, session, secondRun);
      completed = store.Snapshots.ReadPersisted(session).WorkingTime!.CompletedMilliseconds;
      Assert.True(completed > firstCompleted);
      Assert.Equal(completed - firstCompleted, StoredExecutions.ReadWorkingMilliseconds(database, secondRun));
      Assert.Null(store.Snapshots.ReadPersisted(session).WorkingTime!.StartedAt);
    }

    using UrdStore reopened = UrdStore.Open(database.Path);
    SessionWorkingTime restored = reopened.Snapshots.ReadPersisted(session).WorkingTime!;
    Assert.Equal(completed, restored.CompletedMilliseconds);
    Assert.Null(restored.StartedAt);
    Assert.False(restored.HasUnknownDuration);
    Assert.Equal(new SessionWorkingTimeBucket(SessionWorkingTimeCategory.Unattributed, null, null, completed),
        Assert.Single(restored.Breakdown!.Completed));
  }

  [Fact]
  public void ManualCompactionAdmissionStartsWorkingTimeAndExactRetryKeepsIt() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var submission = new ManualCompactionRequest(Guid.NewGuid(), 0, TestLlmSelection.Default);

    var admission = store.Compactions.Start(session, submission, accepting: true)!.Value;
    Assert.True(admission.New);
    DateTimeOffset startedAt = store.Snapshots.ReadPersisted(session).WorkingTime!.StartedAt!.Value;
    Assert.False(store.Compactions.Start(session, submission, accepting: true)!.Value.New);
    Assert.Equal(startedAt, store.Snapshots.ReadPersisted(session).WorkingTime!.StartedAt!.Value);

    Assert.Equal(ExecutionOutcome.Failed,
        store.SessionExecutions.TryFinish(session, submission.OperationId, ExecutionOutcome.Failed)!.Outcome);
    SessionWorkingTime settled = store.Snapshots.ReadPersisted(session).WorkingTime!;
    Assert.Null(settled.StartedAt);
    Assert.False(settled.HasUnknownDuration);
  }

  [Fact]
  public void RecoveryPreservesCompletedTimeAndMarksInterruptedDurationUnknown() {
    using var database = new TemporaryDatabase();
    Guid session;
    var committed = new WorkingTimeCheckpoint(80, [new(SessionWorkingTimeCategory.Model, "generation", null, 80)]);
    using (UrdStore store = TestStore.Open(database)) {
      session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
      Guid firstRun = store.UserMessages.Submit(session, 0,
          new(Guid.NewGuid(), 0, "completed", TestLlmSelection.Default), true, Guid.NewGuid()).Receipt.ExecutionId!.Value;
      store.SessionExecutions.RequestStop(session, firstRun, ownsExecution: true);
      Assert.NotNull(store.SessionExecutions.TryFinish(session, firstRun, ExecutionOutcome.Cancelled,
          canStartQueuedInput: false, committed).Result);

      store.UserMessages.Submit(session, 0,
          new(Guid.NewGuid(), 0, "interrupted", TestLlmSelection.Default), true, Guid.NewGuid());
    }

    using UrdStore reopened = UrdStore.Open(database.Path);
    Assert.NotNull(reopened.Snapshots.ReadPersisted(session).WorkingTime!.StartedAt);
    reopened.RecoverInterruptedExecutions();
    SessionWorkingTime recovered = reopened.Snapshots.ReadPersisted(session).WorkingTime!;
    AssertRecovered(recovered);
    reopened.RecoverInterruptedExecutions();
    AssertRecovered(reopened.Snapshots.ReadPersisted(session).WorkingTime!);

    void AssertRecovered(SessionWorkingTime time) {
      Assert.Equal(committed.Milliseconds, time.CompletedMilliseconds);
      Assert.Null(time.StartedAt);
      Assert.True(time.HasUnknownDuration);
      Assert.Equal(committed.Buckets, time.Breakdown!.Completed);
    }
  }

  private static void SetWorkingStart(TemporaryDatabase database, Guid execution, DateTimeOffset startedAt) =>
      database.Execute($"UPDATE execution_runs SET working_started_at = '{startedAt:O}' WHERE run_id = '{execution:D}';");

  private static SessionExecutionResult StopAndSettle(UrdStore store, Guid session, Guid execution) {
    store.SessionExecutions.RequestStop(session, execution, ownsExecution: true);
    return store.SessionExecutions.TryFinish(session, execution, ExecutionOutcome.Cancelled)!;
  }
}
