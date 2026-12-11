using Urd.Backend.Tests.Support;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Xunit;
using static Urd.Backend.Tests.Storage.SchemaTestDatabase;

namespace Urd.Backend.Tests.Storage;

public sealed class DatabaseSchemaHistoryTests {
  [Fact]
  public void Schema37UpgradePreservesSenderAttributionAndInputOrdinalHighWater() {
    using var database = new TemporaryDatabase();
    Guid sender = Guid.NewGuid(), recipient = Guid.NewGuid(), input = Guid.NewGuid(), run = Guid.NewGuid();
    using (UrdStore store = UrdStore.Open(database.Path)) {
      store.Sessions.CreatePrimary(sender);
      store.Sessions.CreatePrimary(recipient);
      Assert.True(store.UserMessages.Submit(recipient, 0, new(input, 0, "retained question", TestLlmSelection.Default),
          true, run, provenance: InputProvenance.AgentQuestion, senderSessionId: sender).NewlyAccepted);
    }
    database.RecreateSchema(37, """
      UPDATE sqlite_sequence SET seq = 99 WHERE name = 'execution_inputs';
      CREATE VIEW closed_session_usage AS SELECT 'conflict' AS value;
      """);
    database.AssertMigrationFails(37, "closed_session_usage");
    Assert.Equal(1L, database.Scalar("SELECT COUNT(*) FROM pragma_foreign_key_list('execution_inputs') WHERE \"from\" = 'sender_session_id';")); // raw-sql: rollback must restore the old sender foreign key
    Assert.Equal(99L, database.Scalar("SELECT seq FROM sqlite_sequence WHERE name = 'execution_inputs';")); // raw-sql: rollback must preserve the input ordinal high-water mark
    database.Execute("DROP VIEW closed_session_usage;");

    using UrdStore upgraded = database.OpenCurrent();
    Assert.False(upgraded.IsSetupComplete());
    Assert.True(upgraded.DeletePrimarySession(sender));
    Assert.Equal(sender.ToString("D"), database.Scalar($"SELECT sender_session_id FROM execution_inputs WHERE input_id = '{input:D}';")); // raw-sql: sender attribution must survive deletion across the migrated foreign key
    Assert.Equal(99L, database.Scalar("SELECT seq FROM sqlite_sequence WHERE name = 'execution_inputs';")); // raw-sql: migration must preserve the input ordinal high-water mark
    database.AssertForeignKeysValid();
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public void ExactSubagentAssociationsAreConstrainedOnFreshAndMigratedSchemas(bool migrate) {
    using var database = new TemporaryDatabase();
    Guid parent = database.SeedPrimary();
    if (migrate) {
      database.RecreateSchema(38, $"""
        INSERT INTO sessions (session_id, history_revision, kind, parent_session_id, owning_call_id)
        VALUES ('{Guid.NewGuid():D}', 0, 1, '{parent:D}', 'shared-call'),
               ('{Guid.NewGuid():D}', 0, 1, '{parent:D}', 'shared-call');
        """);
    }

    using UrdStore upgraded = database.OpenCurrent();
    if (migrate) {
      Assert.False(upgraded.IsSetupComplete());
      Assert.Equal(2L, database.Scalar("SELECT COUNT(*) FROM sessions WHERE kind = 1 AND owning_request_id IS NULL;")); // raw-sql: don't infer legacy request identity
    }
    database.AssertColumn("sessions", "owning_request_id", "TEXT", required: false);
    Assert.Equal(0L, database.Scalar("SELECT COUNT(*) FROM pragma_foreign_key_list('sessions') WHERE \"from\" = 'owning_request_id';")); // raw-sql: request identity outlives request retention
    database.AssertPartialIndex("sessions_owning_request", "parent_session_id, owning_call_id, owning_request_id", "owning_call_id IS NOT NULL");
    database.AssertPartialIndex("execution_tools_subagent_started", "call_id, run_id", "name = 'subagent' AND started = 1");

    database.Execute(ExactAssociation(parent, "request-A") + ExactAssociation(parent, "request-B"));
    Assert.Equal(new[] { "request-A", "request-B" }, database.ReadRows(
        "SELECT owning_request_id FROM sessions WHERE owning_request_id IS NOT NULL ORDER BY owning_request_id;", row => row.GetString(0)));
    database.AssertConstraintsReject(
        ExactAssociation(parent, "request-A"),
        ExactAssociation(parent, ""),
        $"UPDATE sessions SET owning_request_id = 'primary-request' WHERE session_id = '{parent:D}';",
        $"INSERT INTO sessions (session_id, history_revision, kind, owning_request_id) VALUES ('{Guid.NewGuid():D}', 0, 0, 'primary-request');");
  }

  private static string ExactAssociation(Guid parent, string request) => $"""
    INSERT INTO sessions (session_id, history_revision, kind, parent_session_id, owning_call_id, owning_request_id)
    VALUES ('{Guid.NewGuid():D}', 0, 1, '{parent:D}', 'shared-call', '{request}');
    """;

  [Fact]
  public void Schema59RunHistoryIndexMigrationPreservesTranscriptOnFailureAndRetry() {
    using var database = new TemporaryDatabase();
    Guid input = Guid.NewGuid();
    using UrdStore original = UrdStore.Open(database.Path);
    var execution = original.SubmitPrompt(input: input);
    original.StartFirstRequest(execution);
    Guid session = execution.SessionId;
    TranscriptEntryRef entry = ReadEntry(original, session);
    database.RecreateSchema(59, "CREATE VIEW execution_messages_run_history_order AS SELECT 1;");

    database.AssertMigrationFails(59, "execution_messages_run_history_order");
    Assert.Equal("view", database.SchemaObjectType("execution_messages_run_history_order"));
    AssertHistory(original);
    database.Execute("DROP VIEW execution_messages_run_history_order;");

    using UrdStore reopened = database.OpenCurrent();
    database.AssertRunHistoryIndex();
    AssertHistory(reopened);

    void AssertHistory(UrdStore store) {
      Assert.Equal(entry, ReadEntry(store, session));
      Assert.Equal(RetainedPrompt, store.UserMessages.ReadReceipt(session, input)!.Submission.Text);
    }
  }

  private static TranscriptEntryRef ReadEntry(UrdStore store, Guid session) =>
      Assert.Single(store.History.Read(session, new(TranscriptHistoryMode.Latest, 0)).Entries).Entry;
}
