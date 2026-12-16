using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.Storage;
using Xunit;

namespace Urd.Backend.Tests.Storage;

public sealed class DatabaseSchemaExecutionTests {
  [Fact]
  public void CurrentSchemaEnforcesLinksAndRangesWhileRetainingLargePayloads() {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    Guid run = Guid.NewGuid();
    var identity = new ExecutionIdentity(session, run, 0);
    Guid input = Guid.NewGuid();
    string text = new('x', 17000);
    Assert.True(store.UserMessages.Submit(session, 0,
        new(input, 0, text, TestLlmSelection.Default), true, run, run).NewlyAccepted);
    Guid request = store.SessionExecutions.CreateNextRequest(identity)!.RequestId;
    Assert.Equal(1L, database.Scalar($"SELECT attempt FROM execution_requests WHERE request_id = '{request:D}';")); // raw-sql: current schema creation, rejection or constraint is the subject under test
    database.AssertConstraintsReject(
        $"UPDATE execution_requests SET attempt = 0 WHERE request_id = '{request:D}';",
        $"UPDATE execution_requests SET attempt = 3 WHERE request_id = '{request:D}';");
    Assert.True(store.SessionExecutions.StartRequest(identity, request));
    Assert.Equal(2L, database.Scalar($"SELECT attempt FROM execution_requests WHERE request_id = '{request:D}';")); // raw-sql: current schema creation, rejection or constraint is the subject under test
    Assert.Equal(17000L, database.Scalar($"SELECT length(original_text_utf8) FROM input_decisions WHERE input_id = '{input:D}';")); // raw-sql: current schema creation, rejection or constraint is the subject under test
    database.AssertColumn("input_decisions", "llm_selection_json", "TEXT", required: true);
    database.AssertColumn("execution_tools", "arguments_excerpt", "TEXT", required: true);
    database.AssertColumn("execution_tools", "interrupted", "INTEGER", required: true);
    var toolColumns = database.ReadRows("SELECT name FROM pragma_table_info('execution_tools') ORDER BY cid;", row => row.GetString(0));
    Assert.Equal(new[] { "arguments_json", "result_json", "error" }, toolColumns.TakeLast(3));
    database.AssertColumn("execution_messages", "request_id", "TEXT", required: false);
    database.AssertConstraintsReject(
        $"UPDATE execution_messages SET request_id = NULL WHERE run_id = '{run:D}' AND role = 0;",
        $"""
          INSERT INTO input_decisions
              (session_id, input_id, expected_history_revision, original_text_utf8, decision, run_id, refusal_reason,
                  llm_selection_json)
          VALUES ('{session:D}', '{Guid.NewGuid():D}', 0, X'00', 1, '{Guid.NewGuid():D}', NULL, NULL);
          """);

    string largeArguments = new('a', 17000);
    string largeResult = new('b', 17000);
    database.Execute($"""
      INSERT INTO execution_tools (
          run_id, request_id, call_index, call_id, name, arguments_json, arguments_excerpt, result_json)
      VALUES ('{run:D}', '{request:D}', 0, 'large-call', 'large-tool', '{largeArguments}', 'excerpt', '{largeResult}');
      """);
    Assert.Equal(17000L, database.Scalar("SELECT length(CAST(arguments_json AS BLOB)) FROM execution_tools WHERE call_id = 'large-call';")); // raw-sql: current schema creation, rejection or constraint is the subject under test
    Assert.Equal(17000L, database.Scalar("SELECT length(CAST(result_json AS BLOB)) FROM execution_tools WHERE call_id = 'large-call';")); // raw-sql: current schema creation, rejection or constraint is the subject under test
    Assert.Equal(0L, database.Scalar("SELECT interrupted FROM execution_tools WHERE call_id = 'large-call';")); // raw-sql: new tool calls are not interrupted
    database.AssertConstraintsReject(
        "UPDATE execution_tools SET started = 2 WHERE call_id = 'large-call';",
        "UPDATE execution_tools SET interrupted = 2 WHERE call_id = 'large-call';",
        $"UPDATE execution_inputs SET not_sent = 2 WHERE input_id = '{input:D}';");

    database.AssertConstraintsReject(
        $"""
          INSERT INTO execution_messages (session_id, history_revision, run_id, role, message_id, input_id)
          VALUES ('{session:D}', 0, '{run:D}', 0, '{Guid.NewGuid():D}', '{input:D}');
          """,
        $"""
          INSERT INTO execution_messages (session_id, history_revision, run_id, role, message_id, request_id,
              first_chunk_index, end_chunk_index)
          VALUES ('{session:D}', 0, '{run:D}', 1, '{Guid.NewGuid():D}', '{request:D}', 3, 2);
          """,
        $"""
          INSERT INTO execution_messages (session_id, history_revision, run_id, role, message_id, request_id,
              call_id, tool_name)
          VALUES ('{session:D}', 0, '{run:D}', 2, '{Guid.NewGuid():D}', '{request:D}', NULL, 'missing-call-id');
          """);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public void QueuedExecutionConstraintsApplyToFreshAndMigratedSchemas(bool migrate) {
    using var database = new TemporaryDatabase();
    Guid session = database.SeedPrimary();
    database.Execute($"""
      INSERT INTO execution_runs (session_id, run_id, history_revision, kind, llm_selection_json)
      VALUES ('{session:D}', 'compaction', 0, 1, 'selection');
      INSERT INTO input_decisions (session_id, input_id, expected_history_revision, original_text_utf8, decision, run_id, llm_selection_json)
      VALUES ('{session:D}', 'input1', 0, X'00', 1, 'queued1', 'selection'),
             ('{session:D}', 'input2', 0, X'00', 1, 'queued2', 'selection');
      """); // raw-sql: populate a schema 45-compatible active compaction and inputs

    if (migrate) {
      database.RecreateSchema(45, "DROP INDEX one_active_execution;"); // fail after adding the queued-run column
      database.AssertMigrationFails(45, "one_active_execution");
      Assert.Equal(0L, database.Scalar("SELECT COUNT(*) FROM pragma_table_info('execution_runs') WHERE name = 'queued_after_compaction';")); // raw-sql: column addition rolled back
      Assert.Equal(1L, database.Scalar("SELECT COUNT(*) FROM execution_runs WHERE run_id = 'compaction';")); // raw-sql: failure preserves saved work
      database.Execute("CREATE UNIQUE INDEX one_active_execution ON execution_runs(session_id) WHERE outcome IS NULL;");
      using UrdStore upgraded = database.OpenCurrent();
    }

    Assert.Equal(1L, database.Scalar("SELECT COUNT(*) FROM pragma_foreign_key_list('execution_runs') WHERE \"from\" = 'queued_after_compaction' AND \"table\" = 'execution_runs' AND \"to\" = 'run_id' AND on_delete = 'NO ACTION';")); // raw-sql: verify the queue relationship is enforced
    Assert.Equal(1L, database.Scalar("SELECT COUNT(*) FROM execution_runs WHERE run_id = 'compaction' AND queued_after_compaction IS NULL;")); // raw-sql: existing runs remain active, not queued
    database.Execute($"""
      PRAGMA foreign_keys = ON;
      INSERT INTO execution_runs (session_id, run_id, history_revision, input_id, queued_after_compaction)
      VALUES ('{session:D}', 'queued1', 0, 'input1', 'compaction');
      """);
    database.AssertConstraintsReject(
        $"""
          INSERT INTO execution_runs (session_id, run_id, history_revision, input_id, queued_after_compaction)
          VALUES ('{session:D}', 'queued2', 0, 'input2', 'compaction');
          """,
        "UPDATE execution_runs SET working_started_at = 'started' WHERE run_id = 'queued1';",
        "UPDATE execution_runs SET queued_after_compaction = 'compaction' WHERE run_id = 'compaction';",
        "PRAGMA foreign_keys = ON; UPDATE execution_runs SET queued_after_compaction = 'missing' WHERE run_id = 'queued1';",
        "PRAGMA foreign_keys = ON; DELETE FROM execution_runs WHERE run_id = 'compaction';",
        $"""
          INSERT INTO execution_runs (session_id, run_id, history_revision, kind, llm_selection_json)
          VALUES ('{session:D}', 'other-active', 0, 1, 'selection');
          """);
    database.Execute($"""
      UPDATE execution_runs SET outcome = 0 WHERE run_id = 'queued1';
      INSERT INTO execution_runs (session_id, run_id, history_revision, input_id, queued_after_compaction)
      VALUES ('{session:D}', 'queued2', 0, 'input2', 'compaction');
      PRAGMA foreign_keys = ON;
      DELETE FROM execution_runs WHERE run_id IN ('compaction', 'queued1', 'queued2');
      """);
    database.AssertForeignKeysValid();
  }

  [Theory]
  [InlineData(49, false)]
  [InlineData(49, true)]
  [InlineData(50, false)]
  [InlineData(50, true)]
  public void DeletionUsesIndexedForeignKeyChecks(int schema, bool migrate) {
    using var database = new TemporaryDatabase();
    Guid input = Guid.NewGuid(), request = Guid.Empty;
    ExecutionIdentity execution;
    using (UrdStore store = TestStore.Open(database)) {
      execution = store.SubmitPrompt(input: input);
      if (schema == 49)
        request = store.SessionExecutions.CreateNextRequest(execution)!.RequestId;
    }
    var (firstIndex, secondIndex, expectedId, savedReference) = schema == 49
        ? ("execution_tool_completions_claimed_request", "session_compactions_first_kept_request", request,
            $"SELECT request_id FROM execution_requests WHERE request_id = '{request:D}';")
        : ("execution_runs_queued_after_compaction", "execution_inputs_run", execution.ExecutionId,
            $"SELECT run_id FROM execution_inputs WHERE input_id = '{input:D}';");
    if (migrate) {
      database.RecreateSchema(schema, $"CREATE VIEW {secondIndex} AS SELECT 1;");
      database.AssertMigrationFails(schema, secondIndex);
      Assert.Null(database.SchemaObjectType(firstIndex));
      Assert.Equal(expectedId.ToString("D"), database.Scalar(savedReference)); // raw-sql: verify the original reference after rollback on the old schema.
      database.Execute($"DROP VIEW {secondIndex};");
    }

    using UrdStore reopened = database.OpenCurrent();
    Assert.Equal(expectedId.ToString("D"), database.Scalar(savedReference)); // raw-sql: compare the same reference across the migration.
    List<string> steps = schema == 49
        ? database.ExplainDelete("execution_requests", "request_id")
        : database.ExplainDelete("execution_runs", "session_id");
    Assert.Contains(steps, step => step.StartsWith("SEARCH ", StringComparison.Ordinal) && step.Contains(firstIndex, StringComparison.Ordinal));
    Assert.Contains(steps, step => step.StartsWith("SEARCH ", StringComparison.Ordinal) && step.Contains(secondIndex, StringComparison.Ordinal));
  }
}
