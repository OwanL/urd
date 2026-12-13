using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Xunit;

namespace Urd.Backend.Tests.Storage;

public sealed class ExecutionStorageTests {
  [Fact]
  public void WorkingTimeCheckpointSettlesAtomicallyAndSurvivesReopen() {
    using var database = new TemporaryDatabase();
    Guid session = Guid.NewGuid(), run = Guid.NewGuid();
    var checkpoint = new WorkingTimeCheckpoint(120, [
        new(SessionWorkingTimeCategory.Model, null, null, 70),
        new(SessionWorkingTimeCategory.Tools, null, true, 50)]);
    using (UrdStore store = TestStore.Open(database)) {
      store.Sessions.CreatePrimary(session);
      store.UserMessages.Submit(session, 0, new(Guid.NewGuid(), 0, "input", TestLlmSelection.Default), true, run);
      database.Execute("""
        CREATE TRIGGER reject_working_time BEFORE UPDATE OF completed_working_ms ON sessions
        BEGIN SELECT RAISE(ABORT, 'test rollback'); END;
        """);
      Assert.Throws<SqliteException>(() => store.SessionExecutions.TryFinish(session, run, ExecutionOutcome.Cancelled,
          canStartQueuedInput: false, checkpoint));
      Assert.Equal(0L, database.Scalar("SELECT COUNT(*) FROM session_working_time_buckets;")); // raw-sql: bucket insert rolls back with settlement
      Assert.Equal(0, StoredExecutions.ReadWorkingMilliseconds(database, run));
      database.Execute("DROP TRIGGER reject_working_time;");
      Assert.NotNull(store.SessionExecutions.TryFinish(session, run, ExecutionOutcome.Cancelled,
          canStartQueuedInput: false, checkpoint).Result);
      Assert.NotNull(store.SessionExecutions.TryFinish(session, run, ExecutionOutcome.Cancelled,
          canStartQueuedInput: false, checkpoint).Result);
    }
    using UrdStore reopened = UrdStore.Open(database.Path);
    SessionWorkingTime time = reopened.Snapshots.ReadPersisted(session).WorkingTime!;
    Assert.Equal(120, time.CompletedMilliseconds);
    Assert.Equal(checkpoint.Buckets, time.Breakdown!.Completed);
    Assert.False(time.HasUnknownDuration);
    Assert.Equal(120, StoredExecutions.ReadWorkingMilliseconds(database, run));
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public void RunTimingAfterPauseCountsKnownIntervalsOnceAndDoesNotFillUnknownTime(bool interruptedBeforeCheckpoint) {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id, run = Guid.NewGuid();
    var identity = new ExecutionIdentity(session, run, 0);
    store.UserMessages.Submit(session, 0, new(Guid.NewGuid(), 0, "input", TestLlmSelection.Default), true, run);
    Assert.Contains(run, store.SessionExecutions.RequestInterrupt(identity));
    var checkpoint = new WorkingTimeCheckpoint(90, [new(SessionWorkingTimeCategory.Tools, "read", false, 90)]);
    if (interruptedBeforeCheckpoint) {
      store.RecoverInterruptedExecutions();
    } else {
      store.SessionExecutions.FinishInterrupt(identity, checkpoint);
      store.SessionExecutions.FinishInterrupt(identity, checkpoint);
    }
    Assert.Equal(interruptedBeforeCheckpoint ? (long?)null : 90, StoredExecutions.ReadWorkingMilliseconds(database, run));

    var resume = new ContinuationSubmission(Guid.NewGuid(), 0, run, TestLlmSelection.Default, ResumePaused: true);
    var resumed = store.Pauses.Admit(session, ownExecution: true, (transaction, _, _) => {
      var admission = store.Continuations.Start(transaction, session, 0, resume, accepting: true, pausedExecution: run);
      return (admission?.Receipt, admission?.New == true);
    });
    Assert.True(resumed.Resumed);
    Assert.NotNull(store.SessionExecutions.TryFinish(session, run, ExecutionOutcome.Cancelled,
        canStartQueuedInput: false, checkpoint).Result);

    SessionWorkingTime time = store.Snapshots.ReadPersisted(session).WorkingTime!;
    Assert.Equal(interruptedBeforeCheckpoint ? 90 : 180, time.CompletedMilliseconds);
    Assert.Equal(interruptedBeforeCheckpoint, time.HasUnknownDuration);
    Assert.Equal(interruptedBeforeCheckpoint ? (long?)null : 180, StoredExecutions.ReadWorkingMilliseconds(database, run));
  }

  [Fact]
  public void AdmissionRollsBackReceiptExecutionAndPreparationPromotionTogetherOnCommitFailure() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    Guid session = Guid.NewGuid();
    Assert.Equal(SessionPreparationStatus.Prepared, store.Sessions.PreparePrimary(session, null, null, () => null));
    var submission = new UserMessageSubmission(Guid.NewGuid(), 0, "atomic input", TestLlmSelection.Default);
    Guid execution = Guid.NewGuid();
    database.Execute("""
      CREATE TABLE test_parent (id INTEGER PRIMARY KEY);
      CREATE TABLE test_child (parent_id INTEGER REFERENCES test_parent(id) DEFERRABLE INITIALLY DEFERRED);
      CREATE TRIGGER fail_run AFTER INSERT ON execution_runs
      BEGIN INSERT INTO test_child VALUES (1); END;
      """);

    Assert.Throws<SqliteException>(() => store.UserMessages.Submit(session, 0, submission, true, execution));
    Assert.Null(store.UserMessages.ReadReceipt(session, submission.SubmissionId));
    Assert.Empty(StoredSubmissions.Read(database));
    Assert.Empty(StoredExecutions.Read(database));
    Assert.Equal(SessionPreparationStatus.Prepared, store.Sessions.ReadPreparation(session));
    Assert.Empty(store.WorkspaceTabs.Read().Tabs);

    database.Execute("DROP TRIGGER fail_run;");
    var admitted = store.UserMessages.Submit(session, 0, submission, true, execution);
    Assert.True(admitted.NewlyAccepted);
    Assert.True(admitted.Promoted);
    Assert.Equal(SessionPreparationStatus.Visible, store.Sessions.ReadPreparation(session));
    Assert.Equal(session, Assert.Single(store.WorkspaceTabs.Read().Tabs));
    Assert.Equal(execution, admitted.Receipt.ExecutionId);
    Assert.Equal(execution, Assert.Single(StoredExecutions.Read(database)).ExecutionId);
  }

  [Fact]
  public void RequestClaimsItsContextStamp() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    Guid execution = Guid.NewGuid();
    var identity = new ExecutionIdentity(session, execution, 0);
    store.UserMessages.Submit(session, 0,
        new(Guid.NewGuid(), 0, "input", TestLlmSelection.Default), true, execution);
    LlmRequest first = store.SessionExecutions.CreateNextRequest(identity)!;
    Assert.Equal(new ContextStamp(0, null, 0), first.Stamp);

    Guid request = first.RequestId;
    Assert.True(store.SessionExecutions.StartRequest(identity, request));
    Assert.True(store.LlmResponses.Append(identity, new(request, Guid.NewGuid(), 0, "done", true)));
    Assert.True(store.LlmResponses.CompleteRequest(identity, new(request, ExecutionOutcome.Completed)));
    Assert.Equal(ExecutionOutcome.Completed,
        store.SessionExecutions.TryFinish(session, execution, ExecutionOutcome.Completed)!.Outcome);

    Guid compaction = Guid.NewGuid();
    database.Execute($"""
      INSERT INTO session_compactions (compaction_id, session_id, history_revision, run_id, first_kept_request_id,
          first_kept_message_index, first_kept_run_ordinal, first_kept_request_index, reason, tokens_before,
          tokens_after, created_at, summary)
      VALUES ('{compaction:D}', '{session:D}', 0, '{execution:D}', '{request:D}', 0, 1, 0, 0, 50, 10, 'now', 'summary');
      """); // raw-sql: seed a settled compaction boundary for the claim stamp to report.

    Guid next = Guid.NewGuid();
    var nextIdentity = new ExecutionIdentity(session, next, 0);
    store.UserMessages.Submit(session, 0,
        new(Guid.NewGuid(), 0, "later input", TestLlmSelection.Default), true, next);
    LlmRequest claimed = store.SessionExecutions.CreateNextRequest(nextIdentity)!;
    Assert.Equal(new ContextStamp(0, compaction, 0), claimed.Stamp);
  }

  [Fact]
  public void ToolObservationRetriesRemainScopedAndCannotChangeFactsAfterStop() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    Guid otherSession = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    Guid execution = Guid.NewGuid();
    var identity = new ExecutionIdentity(session, execution, 0);
    store.UserMessages.Submit(session, 0,
        new(Guid.NewGuid(), 0, "input", TestLlmSelection.Default), true, execution);
    Guid request = store.SessionExecutions.CreateNextRequest(identity)!.RequestId;
    Assert.True(store.LlmResponses.RecordToolCall(identity, request, "call", null));
    Assert.True(store.LlmResponses.RecordToolCall(identity, request, "call", null));
    Assert.False(store.LlmResponses.RecordToolCall(identity with { SessionId = otherSession }, request, "call", "foreign"));
    Assert.False(store.LlmResponses.RecordToolCall(identity with { ExecutionId = Guid.NewGuid() }, request, "call", "foreign"));
    Assert.False(store.LlmResponses.RecordToolCall(identity with { HistoryRevision = 1 }, request, "call", "stale"));
    store.SessionExecutions.RequestStop(session, execution, ownsExecution: true);
    Assert.False(store.LlmResponses.RecordToolCall(identity, request, "call", "late"));
    TranscriptEntryDescriptor reserved = Assert.Single(store.History.Read(session,
        new(TranscriptHistoryMode.Latest, 0)).Entries, entry => entry.Entry.Kind == TranscriptEntryKind.Tool);
    Assert.Null(reserved.Tool!.Name);
    Assert.False(reserved.Tool.Started);
    Assert.True(reserved.Tool.IsClosed);
    Assert.Empty(StoredTools.Read(database));
  }

  [Fact]
  public void DiscardRemovesProvisionalResponseAndAllowsFreshOutputWithoutLosingInput() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    Guid execution = Guid.NewGuid();
    var identity = new ExecutionIdentity(session, execution, 0);
    store.UserMessages.Submit(session, 0,
        new(Guid.NewGuid(), 0, "input", TestLlmSelection.Default), true, execution);
    Guid request = store.SessionExecutions.CreateNextRequest(identity)!.RequestId;
    Assert.True(store.SessionExecutions.StartRequest(identity, request));
    Assert.Equal((true, false), store.LlmResponses.DiscardProvisionalResponse(identity, request));
    Assert.True(store.LlmResponses.Append(identity, new(request, Guid.NewGuid(), 0, "discard me", false)));
    Assert.True(store.LlmResponses.RecordToolCall(identity, request, "old-call", "old-tool"));
    Assert.Equal((false, false), store.LlmResponses.DiscardProvisionalResponse(identity with { HistoryRevision = 1 }, request));
    Assert.Equal((true, true), store.LlmResponses.DiscardProvisionalResponse(identity, request));
    Assert.Empty(StoredLlmResponses.Read(database));
    var retained = store.History.Read(session, new(TranscriptHistoryMode.Latest, 0)).Entries;
    Assert.Contains(retained, entry => entry.Entry.Kind == TranscriptEntryKind.User);
    Assert.DoesNotContain(retained, entry => entry.Entry.Kind is TranscriptEntryKind.Text or TranscriptEntryKind.Tool);
    Assert.True(store.LlmResponses.Append(identity, new(request, Guid.NewGuid(), 0, "kept", true)));
    Assert.True(store.LlmResponses.CompleteRequest(identity, new(request, ExecutionOutcome.Completed)));
    Assert.Equal((false, false), store.LlmResponses.DiscardProvisionalResponse(identity, request));
    Assert.Single(StoredLlmResponses.Read(database));
  }

  [Fact]
  public void OutputIdentityAndOrderedContextSurviveReopen() {
    using var database = new TemporaryDatabase();
    Guid session = Guid.NewGuid(), execution = Guid.NewGuid(), output = Guid.NewGuid();
    var identity = new ExecutionIdentity(session, execution, 0);
    Guid requestId;
    using (UrdStore store = TestStore.Open(database)) {
      store.Sessions.CreatePrimary(session);
      store.UserMessages.Submit(session, 0,
          new(Guid.NewGuid(), 0, "first input", TestLlmSelection.Default), true, execution);
      LlmRequest request = store.SessionExecutions.CreateNextRequest(identity)!;
      requestId = request.RequestId;
      Assert.True(store.SessionExecutions.StartRequest(identity, requestId));
      Assert.True(store.LlmResponses.Append(identity,
          new(requestId, output, 0, "part", false)));
      Assert.True(store.LlmResponses.Append(identity,
          new(requestId, output, 1, "🙂 final", true)));
      Assert.True(store.LlmResponses.CompleteRequest(identity,
          new(requestId, ExecutionOutcome.Completed)));
      Assert.Equal(ExecutionOutcome.Completed,
          store.SessionExecutions.TryFinish(session, execution, ExecutionOutcome.Completed)!.Outcome);
    }

    var chunks = StoredLlmResponses.Read(database);
    Assert.Equal(new long[] { 0, 1 }, chunks.Select(chunk => chunk.ChunkIndex));
    Assert.All(chunks, chunk => {
      Assert.Equal(requestId, chunk.RequestId);
      Assert.Equal(output, chunk.ResponseId);
    });
    Assert.Equal(new[] { "part", "🙂 final" }, chunks.Select(chunk => System.Text.Encoding.UTF8.GetString(chunk.Bytes)));
    Assert.Equal(new[] { false, true }, chunks.Select(chunk => chunk.Final));

    using UrdStore reopened = UrdStore.Open(database.Path);
    Guid nextExecution = Guid.NewGuid();
    var nextIdentity = new ExecutionIdentity(session, nextExecution, 0);
    reopened.UserMessages.Submit(session, 0,
        new(Guid.NewGuid(), 0, "second input", TestLlmSelection.Default), true, nextExecution);
    LlmRequest next = reopened.SessionExecutions.CreateNextRequest(nextIdentity)!;
    Assert.Equal(new[] { ChatRole.User, ChatRole.Assistant, ChatRole.User },
        next.Messages.Select(message => message.Role));
    Assert.Equal(new[] { "first input", "part🙂 final", "second input" },
        next.Messages.Select(message => message.Text));
  }
}
