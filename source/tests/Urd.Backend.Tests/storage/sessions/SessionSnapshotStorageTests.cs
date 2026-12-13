using Microsoft.Extensions.AI;
using Urd.Backend.Tests.Support;
using Urd.Core.Compaction;
using Urd.Core.Execution;
using Urd.Core.Providers;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Xunit;

namespace Urd.Backend.Tests.Storage;

public sealed class SessionSnapshotStorageTests {
  [Fact]
  public void SnapshotReadsOnlyTheIndexedFirstUserPreviewForThisRevision() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    Guid other = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    AppendTurn(other, 0, "other session");
    AppendTurn(session, 0, "old revision");
    database.Execute($"UPDATE sessions SET history_revision = 1 WHERE session_id = '{session:D}';");
    Guid first = AppendTurn(session, 1, "first");
    AppendTurn(session, 1, "last");

    // Poison every omitted body so reading history before trimming would fail.
    database.Execute($"""
      UPDATE input_decisions SET original_text_utf8 = X'FF' WHERE input_id <> '{first:D}';
      UPDATE execution_output SET text_utf8 = X'FF';
      """);

    SessionSnapshot snapshot = store.Snapshots.ReadPersisted(session);
    Assert.Equal("first", snapshot.FirstUserPreview);
    Assert.Empty(snapshot.PendingInputs);
    Assert.NotNull(snapshot.LastSettlement);

    string[] plan = database.ExplainQueryPlan(SnapshotReader.FirstUserSql, ("$session", session), ("$revision", 1L));
    Assert.Contains(plan, step => step.Contains("execution_messages_history_order", StringComparison.Ordinal));
    Assert.DoesNotContain(plan, step => step.Contains("SCAN execution_messages", StringComparison.Ordinal));
    string[] pending = database.ExplainQueryPlan(SnapshotReader.PendingInputsSql,
        ("$run", Guid.NewGuid()), ("$limit", 8), ("$bytes", 256 * 3 + 3));
    Assert.Contains(pending, step => step.Contains("nonterminal_execution_inputs", StringComparison.Ordinal));
    Assert.DoesNotContain(pending, step => step.Contains("SCAN execution_inputs", StringComparison.Ordinal));
    string[] settlement = database.ExplainQueryPlan(SnapshotReader.SnapshotSettlementSql,
        ("$session", session), ("$revision", 1L));
    Assert.Contains(settlement, step => step.Contains("USING INDEX execution_runs_terminal_order", StringComparison.Ordinal));
    Assert.DoesNotContain(settlement, step => step.Contains("TEMP B-TREE", StringComparison.Ordinal));
    string[] active = database.ExplainQueryPlan(SnapshotReader.SnapshotUnsettledSql,
        ("$session", session), ("$revision", 1L));
    Assert.Contains(active, step => step.Contains("USING INDEX one_active_execution", StringComparison.Ordinal));
    Assert.DoesNotContain(active, step => step.Contains("SCAN", StringComparison.Ordinal));

    Guid AppendTurn(Guid sessionId, long revision, string text) {
      Guid input = Guid.NewGuid();
      var run = new ExecutionIdentity(sessionId, Guid.NewGuid(), revision);
      Assert.True(store.UserMessages.Submit(sessionId, revision, new(input, revision, text, TestLlmSelection.Default),
          true, run.ExecutionId).NewlyAccepted);
      Guid request = TranscriptWorkFixture.StartRequest(store, run);
      Assert.True(store.LlmResponses.Append(run, new(request, Guid.NewGuid(), 0, "reply", true)));
      Assert.True(store.LlmResponses.CompleteRequest(run, new(request, ExecutionOutcome.Completed)));
      Assert.Equal(ExecutionOutcome.Completed, store.SessionExecutions.TryFinish(sessionId, run.ExecutionId, ExecutionOutcome.Completed)!.Outcome);
      return input;
    }
  }

  [Fact]
  public void SnapshotContainsOnlyBoundedIdentityAndPreviewUntilAttemptStarts() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    string text = string.Concat(Enumerable.Repeat("pending 🙂", 4000));
    Guid input = Guid.NewGuid(), run = Guid.NewGuid();
    var identity = new ExecutionIdentity(session, run, 0);
    store.UserMessages.Submit(session, 0,
        new(input, 0, text, TestLlmSelection.Default), true, run);
    Assert.Equal(0L, database.Scalar($"SELECT COUNT(*) FROM execution_messages WHERE session_id = '{session:D}' AND message_id = '{input:D}';")); // raw-sql: admission does not place a user entry before the request starts

    SessionSnapshot snapshot = store.Snapshots.ReadPersisted(session);
    Assert.Null(snapshot.FirstUserPreview);
    PendingInputPreview pending = Assert.Single(snapshot.PendingInputs);
    Assert.Equal(input, pending.SubmissionId);
    Assert.Equal(text[..256], pending.Preview);
    Assert.False(pending.IsClaimed);
    Assert.False(pending.CanRemove); // The lead cannot be removed, even before its request is claimed.
    Guid request = store.SessionExecutions.CreateNextRequest(identity)!.RequestId;
    Assert.Equal(pending with { IsClaimed = true }, Assert.Single(store.Snapshots.ReadPersisted(session).PendingInputs));
    Assert.Equal(text, store.UserMessages.ReadReceipt(session, input)!.Submission.Text);
    Assert.True(store.SessionExecutions.StartRequest(identity, request));
    Assert.Empty(store.Snapshots.ReadPersisted(session).PendingInputs);
  }

  [Fact]
  public void FailedSettlementCarriesBoundedErrorsThroughSnapshotsAndReopen() {
    using var database = new TemporaryDatabase();
    Guid session;
    SessionExecutionResult failedRequestSettlement;
    SessionExecutionResult failedRunSettlement;
    string longError = new('x', 2048);
    using (UrdStore store = TestStore.Open(database)) {
      session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
      Guid failedRequestExecution = Admit(store, session);
      var failedRequestIdentity = new ExecutionIdentity(session, failedRequestExecution, 0);
      Guid request = store.SessionExecutions.CreateNextRequest(failedRequestIdentity)!.RequestId;
      Assert.True(store.LlmResponses.CompleteRequest(failedRequestIdentity,
          new(request, ExecutionOutcome.Failed, longError)));
      store.Compactions.RecordError(session, failedRequestExecution, "run-level fallback");
      failedRequestSettlement = store.SessionExecutions.TryFinish(session, failedRequestExecution, ExecutionOutcome.Failed)!;
      Assert.Equal(longError[..1024], failedRequestSettlement.Error);
      Assert.Equal(1024, failedRequestSettlement.Error!.Length);
      Assert.Equal(failedRequestSettlement, store.SessionExecutions.ReadSettlement(session, failedRequestExecution));
      Assert.Equal(failedRequestSettlement, store.Snapshots.ReadPersisted(session).LastSettlement);

      Guid failedRunExecution = Admit(store, session);
      store.Compactions.RecordError(session, failedRunExecution, "saved run error");
      failedRunSettlement = store.SessionExecutions.TryFinish(session, failedRunExecution, ExecutionOutcome.Failed)!;
      Assert.Equal("saved run error", failedRunSettlement.Error);
      Assert.Equal(failedRunSettlement, store.Snapshots.ReadPersisted(session).LastSettlement);
    }

    using (UrdStore reopened = UrdStore.Open(database.Path)) {
      Assert.Equal(failedRequestSettlement, reopened.SessionExecutions.ReadSettlement(session,
          failedRequestSettlement.ExecutionId));
      Assert.Equal(failedRunSettlement, reopened.Snapshots.ReadPersisted(session).LastSettlement);
      Assert.Equal(failedRunSettlement, reopened.SessionExecutions.ReadSettlement(session,
          failedRunSettlement.ExecutionId));

      Guid cancelledExecution = Admit(reopened, session);
      reopened.Compactions.RecordError(session, cancelledExecution, "must not be exposed");
      SessionExecutionResult cancelled = reopened.SessionExecutions.TryFinish(session, cancelledExecution,
          ExecutionOutcome.Cancelled)!;
      Assert.Null(cancelled.Error);
      Assert.Null(reopened.Snapshots.ReadPersisted(session).LastSettlement!.Error);
    }
  }

  [Fact]
  public void ContextUsageUsesReportedInputAndOutputCounts() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    RecordAttempt(store, session, new UsageDetails {
      InputTokenCount = 14, OutputTokenCount = 4, TotalTokenCount = 999
    });

    Assert.Equal(new SessionContextUsage(18, SessionContextUsageSource.Measured), store.Snapshots.ReadPersisted(session).ContextUsage);
    AssertBatchMatchesScalar(store, session);

    string[] plan = database.ExplainQueryPlan(SnapshotReader.ContextUsageSql, ("$session", session), ("$revision", 0L));
    Assert.Contains(plan, step => step.Contains("execution_runs_history_order", StringComparison.Ordinal));
    Assert.Contains(plan, step => step.Contains("execution_requests", StringComparison.Ordinal)
        && step.Contains("INDEX", StringComparison.Ordinal));
    Assert.DoesNotContain(plan, step => step.Contains("TEMP B-TREE", StringComparison.Ordinal));
  }

  [Theory]
  [InlineData(false, false)]
  [InlineData(false, true)]
  [InlineData(true, false)]
  [InlineData(true, true)]
  public void RunningAndStoppedRequestsKeepOnlyCompatibleMeasurements(bool copilot, bool changed) {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    LlmSelection selection = TestLlmSelection.Default;
    if (copilot) {
      selection = selection with {
        Connection = selection.Connection with { Route = ProviderRoute.GitHubCopilot, Authentication = AuthenticationMethod.OAuth },
        ModelApi = LlmApi.OpenAIChatCompletions
      };
    }
    RecordAttempt(store, session, new UsageDetails { InputTokenCount = 10, OutputTokenCount = 2 }, selection);
    if (changed)
      selection = copilot ? selection with { ModelApi = LlmApi.AnthropicMessages } : selection with { ModelId = "other" };
    SessionContextUsage? expected = changed ? null : new(12, SessionContextUsageSource.LastMeasured);
    Guid execution = Admit(store, session, selection);
    var identity = new ExecutionIdentity(session, execution, 0);
    LlmRequest request = store.SessionExecutions.CreateNextRequest(identity)!;
    Assert.True(store.SessionExecutions.StartRequest(identity, request.RequestId));
    Assert.Equal(expected, store.Snapshots.ReadPersisted(session).ContextUsage);
    AssertBatchMatchesScalar(store, session);

    Assert.True(store.LlmResponses.CompleteRequest(identity, new(request.RequestId, ExecutionOutcome.Cancelled)));
    Assert.NotNull(store.SessionExecutions.TryFinish(session, execution, ExecutionOutcome.Cancelled));
    Assert.Equal(expected, store.Snapshots.ReadPersisted(session).ContextUsage);
    AssertBatchMatchesScalar(store, session);
  }

  [Fact]
  public void NegativeProviderUsageCountsRemainUnknown() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    RecordAttempt(store, session, new UsageDetails { InputTokenCount = -1, OutputTokenCount = 3 });

    Assert.Null(store.Snapshots.ReadPersisted(session).ContextUsage);
  }

  [Fact]
  public void ContextUsageFromPriorHistoryRevisionIsUnknown() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    (Guid execution, _) = RecordAttempt(store, session, new UsageDetails { InputTokenCount = 10, OutputTokenCount = 2 });
    Guid input = Guid.Parse((string)database.Scalar($"SELECT input_id FROM execution_runs WHERE run_id = '{execution:D}';")!);
    store.MessageEdits.Replace(session, new(Guid.NewGuid(), new(execution, input, MessageRole.User, 0),
        "replacement", TestLlmSelection.Default));

    Assert.Null(store.Snapshots.ReadPersisted(session).ContextUsage);
  }

  [Fact]
  public void NewCompactionProvidesEstimateUntilAMatchingRequestIsAttempted() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    (Guid execution, Guid request) = RecordAttempt(store, session,
        new UsageDetails { InputTokenCount = 100, OutputTokenCount = 20 });
    AddCompaction(database, session, execution, request, tokensBefore: 1000, tokensAfter: 400);

    Assert.Equal(new SessionContextUsage(400, SessionContextUsageSource.Estimated), store.Snapshots.ReadPersisted(session).ContextUsage);
    AssertBatchMatchesScalar(store, session);
    RecordAttempt(store, session, new UsageDetails { InputTokenCount = 22, OutputTokenCount = 3 });
    Assert.Equal(new SessionContextUsage(25, SessionContextUsageSource.Measured), store.Snapshots.ReadPersisted(session).ContextUsage);
    AssertBatchMatchesScalar(store, session);
    RecordAttempt(store, session, usage: null);
    Assert.Equal(new SessionContextUsage(25, SessionContextUsageSource.LastMeasured),
        store.Snapshots.ReadPersisted(session).ContextUsage);
    AssertBatchMatchesScalar(store, session);
  }

  [Fact]
  public void MetricsBatchHandlesMultipleSessionsAndMissingIds() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    Guid empty = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    Guid measured = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    RecordAttempt(store, measured, new UsageDetails { InputTokenCount = 5, OutputTokenCount = 3 });
    AssertBatchMatchesScalar(store, empty, measured, empty);
    Assert.Empty(store.Snapshots.ReadMetricsBatch([]));
    Assert.Single(store.Snapshots.ReadMetricsBatch([empty, Guid.NewGuid()]));
    Assert.Throws<ArgumentOutOfRangeException>(() => store.Snapshots.ReadMetricsBatch(new Guid[129]));
    var tab = store.Snapshots.ReadTabState(measured);
    var snapshot = store.Snapshots.ReadPersisted(measured);
    Assert.Equal(snapshot.HistoryRevision, tab.HistoryRevision);
    Assert.Equal(snapshot.UnsettledExecutionId, tab.UnsettledExecutionId);
    Assert.Equal(snapshot.LastSettlement?.Outcome, tab.LastOutcome);
    Assert.Equal(snapshot.Title, tab.Title);
  }

  private static void AssertBatchMatchesScalar(UrdStore store, params Guid[] sessions) {
    var batch = store.Snapshots.ReadMetricsBatch(sessions);
    Assert.Equal(sessions.Distinct().Count(), batch.Count);
    foreach (Guid session in sessions)
      Assert.Equal(store.Snapshots.ReadMetrics(session), batch[session]);
  }

  private static (Guid Execution, Guid Request) RecordAttempt(UrdStore store, Guid session, UsageDetails? usage,
      LlmSelection? selection = null) {
    Guid execution = Admit(store, session, selection);
    var identity = new ExecutionIdentity(session, execution, 0);
    LlmRequest request = store.SessionExecutions.CreateNextRequest(identity)!;
    Assert.True(store.SessionExecutions.StartRequest(identity, request.RequestId));
    Assert.True(store.LlmResponses.CompleteRequest(identity,
        new(request.RequestId, ExecutionOutcome.Failed, "request failed", Usage: usage)));
    Assert.Equal(ExecutionOutcome.Failed, store.SessionExecutions.TryFinish(session, execution, ExecutionOutcome.Failed)!.Outcome);
    return (execution, request.RequestId);
  }

  private static void AddCompaction(TemporaryDatabase database, Guid session, Guid execution, Guid request,
      long tokensBefore, long tokensAfter) {
    Guid compactionId = Guid.NewGuid();
    long runOrdinal = (long)database.Scalar($"SELECT ordinal FROM execution_runs WHERE run_id = '{execution:D}';")!;
    DateTimeOffset created = DateTimeOffset.UtcNow;
    database.Execute($"""
      INSERT INTO session_compactions (compaction_id, session_id, history_revision, run_id,
          first_kept_request_id, first_kept_message_index, first_kept_run_ordinal, first_kept_request_index,
          reason, tokens_before, tokens_after, created_at, summary)
      VALUES ('{compactionId:D}', '{session:D}', 0, '{execution:D}', '{request:D}', 0, {runOrdinal}, 0,
          {(int)CompactionReason.Manual}, {tokensBefore}, {tokensAfter}, '{created:O}', 'fixture summary');
      INSERT INTO execution_messages (session_id, history_revision, run_id, role, message_id, created_at)
      VALUES ('{session:D}', 0, '{execution:D}', 4, '{compactionId:D}', '{created:O}');
      """);
  }

  private static Guid Admit(UrdStore store, Guid session, LlmSelection? selection = null) {
    Guid execution = Guid.NewGuid();
    store.UserMessages.Submit(session, 0,
        new(Guid.NewGuid(), 0, "failure", selection ?? TestLlmSelection.Default), accepting: true,
        proposedExecutionId: execution);
    return execution;
  }
}
