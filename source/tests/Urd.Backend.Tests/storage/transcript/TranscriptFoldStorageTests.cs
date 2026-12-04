using System.Text.Json;
using Microsoft.Data.Sqlite;
using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Storage;

public sealed class TranscriptFoldStorageTests {
  [Fact]
  public void SettlementPersistsIntermediateTextAndBackgroundCompletionThroughReopen() {
    using var database = new TemporaryDatabase();
    Guid session, run;
    StoredTranscriptFold fold;
    using (UrdStore store = UrdStore.Open(database.Path)) {
      session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
      var history = Begin(store, session);
      run = history.Identity.ExecutionId;
      ToolReply(store, history.Identity, history.Request, "fake", background: true);
      Assert.Empty(StoredTranscriptFolds.Read(database));
      Guid answer = Next(store, history.Identity);
      Assert.Empty(StoredTranscriptFolds.Read(database));
      Answer(store, history.Identity, answer, "answer");
      Assert.Empty(StoredTranscriptFolds.Read(database));
      long before = store.Positions.Summary(session, 0).PositionVersion;
      Assert.Equal(ExecutionOutcome.Completed, store.Executions.TryFinish(session, run, ExecutionOutcome.Completed)!.Outcome);
      fold = Assert.Single(StoredTranscriptFolds.Read(database));
      Assert.Equal(session, fold.SessionId);
      Assert.Equal(run, fold.RunId);
      Assert.Equal(0, fold.HistoryRevision);
      Assert.Equal(before + 1, store.Positions.Summary(session, 0).PositionVersion);
      Assert.Equal(new[] { TranscriptEntryKind.Text, TranscriptEntryKind.Tool,
          TranscriptEntryKind.ToolCompletion, TranscriptEntryKind.Text },
          StoredTranscriptFolds.ReadEntries(database, fold).Select(entry => entry.Kind));
      Assert.NotNull(store.Executions.TryFinish(session, run, ExecutionOutcome.Completed));
      Assert.Equal(fold, Assert.Single(StoredTranscriptFolds.Read(database)));
    }
    using UrdStore reopened = UrdStore.Open(database.Path);
    Assert.Equal(fold, Assert.Single(StoredTranscriptFolds.Read(database)));
  }

  [Theory]
  [InlineData("ask_agent", false)]
  [InlineData("fake", true)]
  public void ConversationBoundariesExcludeEarlierWork(string firstTool, bool steering) {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var history = Begin(store, session);
    ToolReply(store, history.Identity, history.Request, firstTool);
    if (steering)
      Assert.True(store.UserMessages.Submit(session, 0, new(Guid.NewGuid(), 0, "steer", TestLlmSelection.Default),
          true, history.Identity.ExecutionId, history.Identity.ExecutionId).NewlyAccepted);
    Guid second = Next(store, history.Identity);
    ToolReply(store, history.Identity, second, "later");
    Guid answer = Next(store, history.Identity);
    Answer(store, history.Identity, answer, "answer");
    Assert.NotNull(store.Executions.TryFinish(session, history.Identity.ExecutionId, ExecutionOutcome.Completed));
    StoredTranscriptFold fold = Assert.Single(StoredTranscriptFolds.Read(database));
    Assert.Equal(new StoredFoldEntry[] {
      new(TranscriptEntryKind.Text, null), new(TranscriptEntryKind.Tool, "later"), new(TranscriptEntryKind.Text, null)
    }, StoredTranscriptFolds.ReadEntries(database, fold));
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public void FoldStartsAfterCompactionOrForeignRunCompletion(bool compaction) {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var preceding = CompleteFold(store, session);
    var history = Begin(store, session);
    ToolReply(store, history.Identity, history.Request, "earlier");
    InsertHistoryBoundary(database, history.Identity, preceding.Identity.ExecutionId, compaction);
    ToolReply(store, history.Identity, Next(store, history.Identity), "later");
    Answer(store, history.Identity, Next(store, history.Identity), "answer");
    Assert.NotNull(store.Executions.TryFinish(session, history.Identity.ExecutionId, ExecutionOutcome.Completed));

    StoredTranscriptFold fold = Assert.Single(StoredTranscriptFolds.Read(database),
        fold => fold.RunId == history.Identity.ExecutionId);
    Assert.Equal(new StoredFoldEntry[] {
      new(TranscriptEntryKind.Text, null), new(TranscriptEntryKind.Tool, "later"), new(TranscriptEntryKind.Text, null)
    }, StoredTranscriptFolds.ReadEntries(database, fold));
  }

  [Theory]
  [InlineData(null, false)]
  [InlineData("", false)]
  [InlineData(" \r\n\u2003", false)]
  [InlineData("answer", true)]
  public void InvisibleAnswersAndFailedOrActiveRunsHaveNoFold(string? answerText, bool fail) {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var history = Begin(store, session);
    ToolReply(store, history.Identity, history.Request, "fake");
    Guid answer = Next(store, history.Identity);
    if (answerText is not null) {
      Answer(store, history.Identity, answer, answerText);
      Assert.NotNull(store.Executions.TryFinish(session, history.Identity.ExecutionId,
          fail ? ExecutionOutcome.Failed : ExecutionOutcome.Completed));
    }
    Assert.Empty(StoredTranscriptFolds.Read(database));
  }

  [Fact]
  public void EditRemovesRewoundFoldAndClosureCascadesOnlyOwnedFolds() {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    Guid other = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var first = CompleteFold(store, session);
    var second = CompleteFold(store, session);
    CompleteFold(store, other);
    Assert.Equal(3, StoredTranscriptFolds.Read(database).Count);
    MessageEditReceipt edit = store.MessageEdits.Replace(session, new(Guid.NewGuid(),
        new(second.Identity.ExecutionId, second.Input, MessageRole.User, 0), "replacement", TestLlmSelection.Default));
    var remaining = StoredTranscriptFolds.Read(database);
    Assert.Equal(2, remaining.Count);
    Assert.Contains(remaining, fold => fold.RunId == first.Identity.ExecutionId && fold.HistoryRevision == 1);
    Assert.DoesNotContain(remaining, fold => fold.RunId == second.Identity.ExecutionId);
    Assert.NotNull(store.Executions.TryFinish(session, edit.ExecutionId, ExecutionOutcome.Cancelled));
    Assert.True(store.DeletePrimarySession(session));
    Assert.Equal(other, Assert.Single(StoredTranscriptFolds.Read(database)).SessionId);
    Assert.Equal(0L, database.Scalar("SELECT COUNT(*) FROM pragma_foreign_key_check;")); // raw-sql: check cascade integrity
  }

  [Fact]
  public void MigrationRollbackPreservesVersionAndHistoryThenRetryBackfills() {
    using var database = new TemporaryDatabase();
    Guid session;
    long first, answer, version;
    using (UrdStore store = UrdStore.Open(database.Path)) {
      session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
      CompleteFold(store, session);
      StoredTranscriptFold fold = Assert.Single(StoredTranscriptFolds.Read(database));
      first = fold.FirstEntryOrdinal;
      answer = fold.AnswerEntryOrdinal;
      version = store.Positions.Summary(session, 0).PositionVersion;
    }
    database.RemoveMarkdownImageDimensions();
    database.RemoveUsageRollupSchema();
    database.RemoveFoldSchema();
    database.Execute("""
      PRAGMA user_version = 60;
      CREATE TRIGGER reject_fold_publication BEFORE UPDATE OF position_version ON sessions
      BEGIN SELECT RAISE(ABORT, 'reject fold publication'); END;
      """);
    SqliteException failure = Assert.Throws<SqliteException>(() => UrdStore.Open(database.Path));
    Assert.Contains("reject fold publication", failure.Message, StringComparison.Ordinal);
    Assert.Equal(60L, database.Scalar("PRAGMA user_version;")); // raw-sql: failure keeps the input schema version
    Assert.Null(database.Scalar("SELECT name FROM sqlite_schema WHERE name = 'transcript_folds';")); // raw-sql: fold table creation rolled back
    Assert.Null(database.Scalar("SELECT name FROM pragma_table_info('execution_runs') WHERE name = 'working_ms';")); // raw-sql: run column addition rolled back
    Assert.Equal(version, database.Scalar($"SELECT position_version FROM sessions WHERE session_id = '{session:D}';")); // raw-sql: the blocked migration leaves the old layout version intact
    Assert.Equal(1L, database.Scalar($"SELECT COUNT(*) FROM execution_messages WHERE ordinal = {answer};")); // raw-sql: the exclusive answer row survives rollback
    database.Execute("DROP TRIGGER reject_fold_publication;");
    using UrdStore reopened = UrdStore.Open(database.Path);
    StoredTranscriptFold backfilled = Assert.Single(StoredTranscriptFolds.Read(database));
    Assert.Equal(first, backfilled.FirstEntryOrdinal);
    Assert.Equal(answer, backfilled.AnswerEntryOrdinal);
    Assert.Null(backfilled.WorkingMilliseconds);
    Assert.Equal(TemporaryDatabase.CurrentSchemaVersion, database.Scalar("PRAGMA user_version;")); // raw-sql: retry advances the input schema version
    Assert.Equal(version + 1, reopened.Positions.Summary(session, 0).PositionVersion);
  }

  private static void InsertHistoryBoundary(TemporaryDatabase database, ExecutionIdentity run, Guid precedingRun,
      bool compaction) {
    // Exercise timeline order without running a real compaction or orchestrating independently finishing tools.
    if (compaction) {
      database.Execute($"""
        INSERT INTO execution_messages (session_id, history_revision, run_id, role, message_id)
        VALUES ('{run.SessionId:D}', 0, '{run.ExecutionId:D}', {(int)TranscriptEntryKind.Compaction}, '{Guid.NewGuid():D}');
        """);
      return;
    }

    database.Execute($"""
      INSERT INTO execution_messages (session_id, history_revision, run_id, role, message_id, request_id, call_id, tool_name)
      SELECT '{run.SessionId:D}', 0, t.run_id, {(int)TranscriptEntryKind.ToolCompletion}, '{Guid.NewGuid():D}',
          t.request_id, t.call_id, t.name FROM execution_tools t WHERE t.run_id = '{precedingRun:D}';
      """);
  }

  private static (ExecutionIdentity Identity, Guid Request, Guid Input) Begin(UrdStore store, Guid session) {
    Guid run = Guid.NewGuid(), input = Guid.NewGuid();
    var identity = new ExecutionIdentity(session, run, 0);
    Assert.True(store.UserMessages.Submit(session, 0, new(input, 0, "request", TestLlmSelection.Default), true, run).NewlyAccepted);
    return (identity, Next(store, identity), input);
  }

  private static Guid Next(UrdStore store, ExecutionIdentity identity) {
    Guid request = store.Executions.CreateNextRequest(identity)!.RequestId;
    Assert.True(store.Executions.StartRequest(identity, request));
    return request;
  }

  private static void ToolReply(UrdStore store, ExecutionIdentity identity, Guid request, string name, bool background = false) {
    string call = Guid.NewGuid().ToString("D");
    Assert.True(store.LlmResponses.Append(identity, new(request, Guid.NewGuid(), 0, "thinking", true)));
    Assert.True(store.LlmResponses.CompleteRequest(identity, new(request, ExecutionOutcome.Completed,
        ToolCalls: [new LlmToolCall(call, name, JsonSerializer.SerializeToElement(new { }))])));
    Assert.True(store.Tools.TryStart(identity, request, call, background: background));
    Assert.True(store.Tools.Complete(identity, request, new(call, ExecutionOutcome.Completed, new ToolOutput("result", []))));
  }

  private static void Answer(UrdStore store, ExecutionIdentity identity, Guid request, string text) {
    Assert.True(store.LlmResponses.Append(identity, new(request, Guid.NewGuid(), 0, text, true)));
    Assert.True(store.LlmResponses.CompleteRequest(identity, new(request, ExecutionOutcome.Completed)));
  }

  private static (ExecutionIdentity Identity, Guid Request, Guid Input) CompleteFold(UrdStore store, Guid session) {
    var history = Begin(store, session);
    ToolReply(store, history.Identity, history.Request, "fake");
    Answer(store, history.Identity, Next(store, history.Identity), "answer");
    Assert.Equal(ExecutionOutcome.Completed, store.Executions.TryFinish(session, history.Identity.ExecutionId, ExecutionOutcome.Completed)!.Outcome);
    return history;
  }

}
