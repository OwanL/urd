using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Xunit;

namespace Urd.Backend.Tests.Storage;

public sealed class DatabaseSchemaPauseTests {
  [Fact]
  public void Schema74UpgradePreservesPriorOutagesAndSeparatesNewStreamTimeoutsOnReopen() {
    using var database = new TemporaryDatabase();
    ExecutionIdentity execution;
    var outage = new PauseCause(PauseReason.Outage, Guid.NewGuid(), "fixture", () => true);
    using (UrdStore store = TestStore.Open(database)) {
      execution = store.SubmitPrompt();
      store.Pauses.Register(execution, outage, "main");
    }
    database.RecreateSchema(74, "ALTER TABLE execution_pauses ADD COLUMN stream_timeout INTEGER;");
    database.AssertMigrationFails(74, "duplicate column name: stream_timeout");
    database.Execute("ALTER TABLE execution_pauses DROP COLUMN stream_timeout;");

    var original = new SessionPause(PauseReason.Outage, outage.ProviderId, outage.ProviderName, 1);
    using (UrdStore upgraded = database.OpenCurrent()) {
      Assert.Equal(original, Assert.Single(upgraded.Pauses.ReadNotices(execution.SessionId)));
      upgraded.Pauses.Register(execution, outage with { StreamTimeout = StreamTimeout.Model }, "main");
      upgraded.Pauses.Register(execution, outage with { StreamTimeout = StreamTimeout.Transport }, "summary");
    }
    using UrdStore reopened = database.OpenCurrent();
    Assert.Equal([original, original with { StreamTimeout = StreamTimeout.Model },
        original with { StreamTimeout = StreamTimeout.Transport }], reopened.Pauses.ReadNotices(execution.SessionId));
  }

  [Fact]
  public void Schema52UpgradeAddsPauseTablesAtomicallyWithoutLosingExecutionData() {
    using var database = new TemporaryDatabase();
    ExecutionIdentity execution = database.SeedPrompt();
    database.RecreateSchema(52, "CREATE VIEW execution_resume_receipts AS SELECT 1;");
    database.AssertMigrationFails(52, "execution_resume_receipts");
    Assert.Null(database.SchemaObjectType("execution_pauses"));
    database.Execute("DROP VIEW execution_resume_receipts;");

    using UrdStore reopened = database.OpenCurrent();
    Assert.Equal(execution.ExecutionId, reopened.Snapshots.ReadPersisted(execution.SessionId).UnsettledExecutionId);
    Assert.Empty(reopened.Pauses.ReadNotices(execution.SessionId));
  }

  [Fact]
  public void Schema53UpgradeRollsBackAfterCopyAndPreservesPausesAndReceipts() {
    using var database = new TemporaryDatabase();
    Guid provider = Guid.NewGuid();
    ExecutionIdentity identity;
    ContinuationReceipt receipt;
    using (UrdStore store = TestStore.Open(database)) {
      identity = store.SubmitPrompt("paused prompt");
      var cause = new PauseCause(PauseReason.Quota, provider, "fixture", () => true);
      store.Pauses.Register(identity, cause, "main");
      receipt = store.ResumePause(identity);
      store.Pauses.Register(identity, cause, "main");
    }
    database.RecreateSchema(53, """
      ALTER TABLE execution_pauses RENAME TO interrupt_pauses;
      CREATE TABLE execution_pauses (
          pause_id TEXT PRIMARY KEY NOT NULL,
          primary_session_id TEXT NOT NULL REFERENCES sessions(session_id) ON DELETE CASCADE,
          run_id TEXT NOT NULL REFERENCES execution_runs(run_id) ON DELETE CASCADE,
          reason INTEGER NOT NULL CHECK (reason IN (1, 2)),
          provider_id TEXT NOT NULL,
          provider_name TEXT NOT NULL,
          purpose TEXT NOT NULL
      ) STRICT;
      INSERT INTO execution_pauses SELECT * FROM interrupt_pauses;
      DROP TABLE interrupt_pauses;
      CREATE INDEX execution_pauses_primary ON execution_pauses(primary_session_id);
      CREATE VIEW execution_pauses_run AS SELECT 1;
      """);

    string table = database.SchemaSql("execution_pauses");
    object? pauseId = database.Scalar("SELECT pause_id FROM execution_pauses;"); // raw-sql: identity of the row to be copied
    object? selection = database.Scalar("SELECT llm_selection_json FROM execution_resume_receipts;"); // raw-sql: retained resume selection in the source schema
    database.AssertMigrationFails(53, "execution_pauses_run");
    Assert.Equal(table, database.SchemaSql("execution_pauses")); // raw-sql: old table survives rename/copy/drop
    Assert.Equal(1L, database.Scalar("SELECT count(*) FROM sqlite_schema WHERE name = 'execution_pauses_primary';")); // raw-sql: old index restored
    Assert.Equal(0L, database.Scalar("SELECT count(*) FROM sqlite_schema WHERE name = 'provider_pauses';")); // raw-sql: temporary table name rolled back
    Assert.Equal(pauseId, database.Scalar("SELECT pause_id FROM execution_pauses;")); // raw-sql: old pause row survived the rollback
    Assert.Equal(provider.ToString("D"), database.Scalar("SELECT provider_id FROM execution_pauses;")); // raw-sql: provider identity survived the rollback
    Assert.Equal(receipt.OperationId.ToString("D"), database.Scalar("SELECT operation_id FROM execution_resume_receipts;")); // raw-sql: retained operation survived the rollback
    Assert.Equal(selection, database.Scalar("SELECT llm_selection_json FROM execution_resume_receipts;")); // raw-sql: original receipt selection survived the rollback

    database.Execute("DROP VIEW execution_pauses_run; CREATE INDEX execution_pauses_run ON execution_pauses(run_id);");
    using UrdStore reopened = database.OpenCurrent();
    Assert.Equal(receipt, reopened.Continuations.ReadReceipt(identity.SessionId, receipt.OperationId));
    Assert.Equal(new SessionPause(PauseReason.Quota, provider, "fixture", 1), Assert.Single(reopened.Pauses.ReadNotices(identity.SessionId)));
    Assert.Contains(identity.ExecutionId, reopened.SessionExecutions.RequestInterrupt(identity));
    Assert.Equal(new SessionPause(PauseReason.Interrupted, null, null, 1), Assert.Single(reopened.Pauses.ReadNotices(identity.SessionId)));
  }

  [Fact]
  public void Schema54CheckpointTableCollisionPreservesPausedWorkAndAllowsRetry() {
    using var database = new TemporaryDatabase();
    Guid interrupt = Guid.NewGuid();
    ExecutionIdentity identity;
    ContinuationReceipt receipt;
    using (UrdStore store = TestStore.Open(database)) {
      identity = store.SubmitPrompt("paused prompt");
      Assert.True(store.Prepass.WritePruningProgress(identity, Guid.Empty, new("tools", "running", 2, 2), null, null));
      Assert.True(store.Prepass.RecordPreview(identity, "pruning.tools", "retained output", "retained reasoning").Accepted);
      Assert.Contains(identity.ExecutionId, store.SessionExecutions.RequestInterrupt(identity));
      receipt = store.ResumePause(identity);
      Assert.Contains(identity.ExecutionId, store.SessionExecutions.RequestInterrupt(identity, interrupt));
    }
    database.RecreateSchema(54, "CREATE VIEW auxiliary_preview_checkpoints AS SELECT 1;");

    database.AssertMigrationFails(54, "auxiliary_preview_checkpoints");
    Assert.Equal("view", database.SchemaObjectType("auxiliary_preview_checkpoints"));
    Assert.Equal(interrupt.ToString("D"), database.Scalar("SELECT pause_id FROM execution_pauses;")); // raw-sql: source pause identity survives failed open
    Assert.Equal(receipt.OperationId.ToString("D"), database.Scalar("SELECT operation_id FROM execution_resume_receipts;")); // raw-sql: the original resume receipt survives failed open
    Assert.Equal("retained output", database.Scalar("SELECT output_text FROM session_prepass_details;")); // raw-sql: existing prepass data survives failed open

    database.Execute("DROP VIEW auxiliary_preview_checkpoints;");
    using UrdStore reopened = database.OpenCurrent();
    Assert.Equal("table", database.SchemaObjectType("auxiliary_preview_checkpoints"));
    Assert.Equal(receipt, reopened.Continuations.ReadReceipt(identity.SessionId, receipt.OperationId));
    Assert.Equal(interrupt, reopened.Pauses.ReadInterrupt(identity)?.Id);
    Assert.Equal(new SessionPause(PauseReason.Interrupted, null, null, 1), Assert.Single(reopened.Pauses.ReadNotices(identity.SessionId)));
    var detail = Assert.IsType<PrepassDetails>(reopened.PrepassDetails.Read(identity.SessionId, 0, Guid.Empty, "tools", 0, 0));
    Assert.Equal("retained output", detail.Output);
    Assert.Equal("retained reasoning", detail.Reasoning);
  }

  [Fact]
  public void Schema69InterruptResumeMigrationRollsBackAndPreservesCheckpointAndReceipt() {
    using var database = new TemporaryDatabase();
    Guid checkpoint = Guid.NewGuid();
    ExecutionIdentity execution;
    ContinuationReceipt receipt;
    using (UrdStore store = TestStore.Open(database)) {
      execution = store.SubmitPrompt();
      Assert.Contains(execution.ExecutionId, store.SessionExecutions.RequestInterrupt(execution));
      receipt = store.ResumePause(execution);
      Assert.Contains(execution.ExecutionId, store.SessionExecutions.RequestInterrupt(execution, checkpoint));
    }
    database.RecreateSchema(69, "ALTER TABLE execution_pauses ADD COLUMN resume_operation_id TEXT;");

    database.AssertMigrationFails(69, "duplicate column name: resume_operation_id");
    Assert.Null(database.Scalar("SELECT 1 FROM pragma_table_info('execution_resume_receipts') WHERE name = 'expected_interrupt_id';")); // raw-sql: first ALTER is rolled back
    database.Execute("ALTER TABLE execution_pauses DROP COLUMN resume_operation_id;");

    using UrdStore reopened = database.OpenCurrent();
    Assert.Equal(new InterruptControl(checkpoint, null), reopened.Pauses.ReadInterrupt(execution));
    Assert.Equal(receipt, reopened.Continuations.ReadReceipt(execution.SessionId, receipt.OperationId));
  }
}
