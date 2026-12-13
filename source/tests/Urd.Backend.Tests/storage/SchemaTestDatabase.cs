using Microsoft.Data.Sqlite;
using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.Providers;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Xunit;

namespace Urd.Backend.Tests.Storage;

internal static class SchemaTestDatabase {
  internal const string RetainedPrompt = "retained prompt";

  internal static void Seed(this TemporaryDatabase database, Action<UrdStore>? seed = null) {
    using UrdStore store = TestStore.Open(database);
    seed?.Invoke(store);
  }

  internal static Guid SeedPrimary(this TemporaryDatabase database) {
    Guid id = Guid.NewGuid();
    database.Seed(store => store.Sessions.CreatePrimary(id));
    return id;
  }

  internal static ExecutionIdentity SeedPrompt(this TemporaryDatabase database, Guid? input = null, bool startRequest = false) {
    using UrdStore store = TestStore.Open(database);
    ExecutionIdentity execution = store.SubmitPrompt(input: input);
    if (startRequest)
      store.StartFirstRequest(execution);
    return execution;
  }

  internal static ExecutionIdentity SubmitPrompt(this UrdStore store, string text = RetainedPrompt, Guid? input = null,
      LlmSelection? selection = null) {
    var execution = new ExecutionIdentity(Guid.NewGuid(), Guid.NewGuid(), 0);
    store.Sessions.CreatePrimary(execution.SessionId);
    Assert.True(store.UserMessages.Submit(execution.SessionId, 0,
        new(input ?? Guid.NewGuid(), 0, text, selection ?? TestLlmSelection.Default), true, execution.ExecutionId).NewlyAccepted);
    return execution;
  }

  internal static void StartFirstRequest(this UrdStore store, ExecutionIdentity execution) {
    Guid request = store.SessionExecutions.CreateNextRequest(execution)!.RequestId;
    Assert.True(store.SessionExecutions.StartRequest(execution, request));
  }

  internal static ContinuationReceipt ResumePause(this UrdStore store, ExecutionIdentity execution) {
    var resume = new ContinuationSubmission(Guid.NewGuid(), 0, execution.ExecutionId, TestLlmSelection.Default, ResumePaused: true);
    var receipt = new ContinuationReceipt(execution.SessionId, resume.OperationId, execution.ExecutionId);
    var resumed = store.Pauses.Admit(execution.SessionId, ownExecution: true, (transaction, _, _) => {
      var admission = store.Continuations.Start(transaction, execution.SessionId, 0, resume, accepting: true,
          pausedExecution: execution.ExecutionId);
      return (admission?.Receipt, admission?.New == true);
    });
    Assert.Equal(receipt, resumed.Receipt);
    Assert.True(resumed.Resumed);
    return receipt;
  }

  internal static void AssertVersion(this TemporaryDatabase database, long version) =>
      Assert.Equal(version, database.Scalar("PRAGMA user_version;"));

  internal static void AssertMigrationFails(this TemporaryDatabase database, long version, string conflict) {
    database.AssertVersion(version);
    var failure = Assert.Throws<SqliteException>(() => UrdStore.Open(database.Path).Dispose());
    Assert.Contains(conflict, failure.Message, StringComparison.Ordinal);
    database.AssertVersion(version);
  }

  internal static UrdStore OpenCurrent(this TemporaryDatabase database) {
    UrdStore store = UrdStore.Open(database.Path);
    try {
      database.AssertVersion(TemporaryDatabase.CurrentSchemaVersion);
      return store;
    } catch {
      store.Dispose();
      throw;
    }
  }

  internal static void AssertConstraintsReject(this TemporaryDatabase database, params string[] statements) {
    foreach (string statement in statements) {
      var failure = Assert.Throws<SqliteException>(() => database.Execute(statement));
      Assert.True(failure.SqliteErrorCode == 19, $"Expected a SQLite constraint failure for: {statement}\n{failure.Message}");
    }
  }

  internal static void AssertColumn(this TemporaryDatabase database, string table, string column, string type, bool required) {
    var actual = Assert.Single(database.ReadRows(
        $"SELECT type, \"notnull\" FROM pragma_table_info('{table}') WHERE name = '{column}';",
        row => (row.GetString(0), row.GetBoolean(1))));
    Assert.Equal((type, required), actual);
  }

  internal static object? SchemaObjectType(this TemporaryDatabase database, string name) =>
      database.Scalar($"SELECT type FROM sqlite_schema WHERE name = '{name}';");

  internal static string SchemaSql(this TemporaryDatabase database, string name) =>
      Assert.IsType<string>(database.Scalar($"SELECT sql FROM sqlite_schema WHERE name = '{name}';"));

  internal static void AssertPartialIndex(this TemporaryDatabase database, string name, string columns, string predicate) {
    Assert.Equal("index", database.SchemaObjectType(name));
    string sql = database.SchemaSql(name);
    Assert.Contains($"({columns})", sql, StringComparison.Ordinal);
    Assert.EndsWith($"WHERE {predicate}", sql.TrimEnd(';'), StringComparison.Ordinal);
  }

  internal static void AssertForeignKeysValid(this TemporaryDatabase database) =>
      Assert.Equal(0L, database.Scalar("SELECT COUNT(*) FROM pragma_foreign_key_check;"));

  internal static SqliteConnection OpenFixtureConnection(this TemporaryDatabase database) {
    var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
      DataSource = database.Path,
      Pooling = false
    }.ToString());
    try {
      connection.Open();
      return connection;
    } catch {
      connection.Dispose();
      throw;
    }
  }

  internal static List<string> ExplainDelete(this TemporaryDatabase database, string table, string key) =>
      database.ReadRows($"""
        PRAGMA foreign_keys = ON;
        CREATE TEMP TABLE closing (id TEXT PRIMARY KEY) WITHOUT ROWID;
        EXPLAIN QUERY PLAN DELETE FROM {table} WHERE {key} IN closing;
        """, row => row.GetString(3));

  internal static void AssertRunHistoryIndex(this TemporaryDatabase database) =>
      database.AssertPartialIndex("execution_messages_run_history_order", "run_id, session_id, history_revision, ordinal", "role <> 4");
}
