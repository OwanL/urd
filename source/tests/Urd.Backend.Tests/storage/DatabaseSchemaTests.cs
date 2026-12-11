using Microsoft.Data.Sqlite;
using Urd.Backend.Tests.Support;
using Urd.Core.Storage;
using Xunit;
using static Urd.Backend.Tests.Support.TemporaryDatabase;

namespace Urd.Backend.Tests.Storage;

public sealed class DatabaseSchemaTests {
  [Fact]
  public void FreshDatabaseCreatesAndReopensCurrentSchema() {
    using var database = new TemporaryDatabase();
    Guid primary = Guid.NewGuid();
    using (UrdStore store = UrdStore.Open(database.Path)) {
      database.AssertVersion(CurrentSchemaVersion);
      store.Sessions.CreatePrimary(primary);
    }

    using UrdStore reopened = database.OpenCurrent();
    Assert.Equal(primary, Assert.Single(reopened.Sessions.ListPrimaryIds(null).SessionIds));
    database.AssertColumn("execution_runs", "created_at", "TEXT", required: true);
    Assert.Contains("strftime('%Y-%m-%dT%H:%M:%fZ', 'now')",
        Assert.IsType<string>(database.Scalar("SELECT dflt_value FROM pragma_table_info('execution_runs') WHERE name = 'created_at';")), // raw-sql: durable execution start timestamp default
        StringComparison.Ordinal);
    Assert.Equal("table", database.SchemaObjectType("session_prepass_details"));
    database.AssertColumn("session_prepass_details", "used_session_model", "INTEGER", required: true);
    database.AssertRunHistoryIndex();
  }

  [Fact]
  public void Schema36RetryMarksSetupCompleteAndPreservesData() {
    using var database = new TemporaryDatabase();
    Guid session = database.SeedPrimary();
    database.RecreateSchema(36, "CREATE VIEW setup_completion AS SELECT 'preserved' AS value;");

    database.AssertMigrationFails(36, "setup_completion");
    Assert.Equal("preserved", database.Scalar("SELECT value FROM setup_completion;")); // raw-sql: conflicting witness survived rollback
    Assert.Equal(session.ToString("D"), database.Scalar("SELECT session_id FROM sessions;")); // raw-sql: rollback preserves the session
    database.Execute("DROP VIEW setup_completion;");

    using UrdStore upgraded = database.OpenCurrent();
    Assert.True(upgraded.IsSetupComplete());
    Assert.Equal(session, Assert.Single(upgraded.Sessions.ListPrimaryIds(null).SessionIds));
  }

  [Fact]
  public void ConsecutiveMigrationsRollBackTogetherAndCanRetry() {
    using var database = new TemporaryDatabase();
    SeedMigrationWitness(database);
    using var connection = database.OpenFixtureConnection();

    Assert.Throws<SqliteException>(() => DatabaseMigrations.Upgrade(connection, 38, new Dictionary<int, string[]> {
      [36] = ["ALTER TABLE migration_data ADD COLUMN migrated TEXT; CREATE TABLE migration_marker (value TEXT NOT NULL); UPDATE migration_data SET value = 'changed';"],
      [37] = ["INSERT INTO missing_migration_table VALUES ('fail');"]
    }));

    database.AssertVersion(36);
    Assert.Equal("before", database.Scalar("SELECT value FROM migration_data;")); // raw-sql: failed migration must preserve data
    Assert.Equal(0L, database.Scalar("SELECT COUNT(*) FROM pragma_table_info('migration_data') WHERE name = 'migrated';")); // raw-sql: failed migration must roll back schema
    Assert.Null(database.SchemaObjectType("migration_marker"));

    DatabaseMigrations.Upgrade(connection, 38, new Dictionary<int, string[]> {
      [36] = ["ALTER TABLE migration_data ADD COLUMN migration_36 INTEGER NOT NULL DEFAULT 1;"],
      [37] = ["CREATE TABLE migration_marker (value TEXT NOT NULL);", "INSERT INTO migration_marker VALUES ('complete');"]
    });
    database.AssertVersion(38);
    Assert.Equal(1L, database.Scalar("SELECT migration_36 FROM migration_data;")); // raw-sql: first migration applied on retry
    Assert.Equal("complete", database.Scalar("SELECT value FROM migration_marker;")); // raw-sql: second migration applied on retry
  }

  [Fact]
  public void MissingMigrationFailsBeforeChangingDatabase() {
    using var database = new TemporaryDatabase();
    SeedMigrationWitness(database);
    using var connection = database.OpenFixtureConnection();

    Assert.Throws<InvalidOperationException>(() => DatabaseMigrations.Upgrade(connection, 38,
        new Dictionary<int, string[]> { [36] = ["UPDATE migration_data SET value = 'changed';"] }));

    database.AssertVersion(36);
    Assert.Equal("before", database.Scalar("SELECT value FROM migration_data;")); // raw-sql: missing migration must not partially apply earlier steps
  }

  [Theory]
  [InlineData(35, "Urd build that created it", "different data folder")]
  [InlineData(0, "different data folder", null)]
  public void UnsupportedOlderDatabasesAreRejectedAndPreserved(int version, string guidance, string? otherGuidance) {
    using var database = new TemporaryDatabase();
    SeedRejectionWitness(database, version);

    NotSupportedException error = Assert.Throws<NotSupportedException>(() => UrdStore.Open(database.Path).Dispose());
    Assert.Contains(guidance, error.Message, StringComparison.OrdinalIgnoreCase);
    if (otherGuidance is not null)
      Assert.Contains(otherGuidance, error.Message, StringComparison.OrdinalIgnoreCase);
    AssertRejectionPreserved(database, version, error);
  }

  [Fact]
  public void NewerDatabaseIsRejectedWithoutDowngrade() {
    using var database = new TemporaryDatabase();
    long version = CurrentSchemaVersion + 1;
    SeedRejectionWitness(database, version);

    NotSupportedException error = Assert.Throws<NotSupportedException>(() => UrdStore.Open(database.Path).Dispose());
    Assert.Contains("newer Urd build", error.Message, StringComparison.OrdinalIgnoreCase);
    AssertRejectionPreserved(database, version, error);
  }

  private static void SeedMigrationWitness(TemporaryDatabase database) =>
      database.Execute("CREATE TABLE migration_data (value TEXT NOT NULL); INSERT INTO migration_data VALUES ('before'); PRAGMA user_version = 36;");

  private static void SeedRejectionWitness(TemporaryDatabase database, long version) =>
      database.Execute($"CREATE TABLE retained (value TEXT NOT NULL); INSERT INTO retained VALUES ('preserved'); PRAGMA user_version = {version};");

  private static void AssertRejectionPreserved(TemporaryDatabase database, long version, NotSupportedException error) {
    Assert.DoesNotContain("delete", error.Message, StringComparison.OrdinalIgnoreCase);
    Assert.True(File.Exists(database.Path));
    database.AssertVersion(version);
    Assert.Equal("preserved", database.Scalar("SELECT value FROM retained;")); // raw-sql: witness survived incompatible open
  }
}
