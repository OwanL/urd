using Urd.Backend.Tests.Support;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Xunit;

namespace Urd.Backend.Tests.Storage;

public sealed class DatabaseSchemaSessionTests {
  [Fact]
  public void SnoozeMigrationRejectsAConflictingColumnAndRetainsExistingSessions() {
    using var database = new TemporaryDatabase();
    Guid sessionId = database.SeedPrimary();

    database.RecreateSchema(43, "ALTER TABLE sessions ADD COLUMN snoozed_until_ms TEXT;");
    database.AssertMigrationFails(43, "snoozed_until_ms");
    Assert.Equal(sessionId.ToString("D"), database.Scalar("SELECT session_id FROM sessions;")); // raw-sql: failed migration preserves the existing session
    database.Execute("ALTER TABLE sessions DROP COLUMN snoozed_until_ms;");

    using UrdStore upgraded = database.OpenCurrent();
    Assert.Null(upgraded.Sessions.Read(sessionId)!.SnoozedUntil);
    Assert.Equal("snoozed_until_ms", database.Scalar("SELECT name FROM pragma_index_info('sessions_snoozed_until');")); // raw-sql: the migration indexes the actual deadline
  }

  [Fact]
  public void Schema55WorkingTimeMigrationPreservesDataOnFailureAndRetry() {
    using var database = new TemporaryDatabase();
    Guid session = database.SeedPrimary();
    database.RecreateSchema(55, $"""
      UPDATE sessions SET completed_working_ms = 1234, working_time_incomplete = 1 WHERE session_id = '{session:D}';
      CREATE VIEW session_working_time_buckets AS SELECT 1;
      """);

    database.AssertMigrationFails(55, "session_working_time_buckets");
    Assert.Equal(1234L, database.Scalar("SELECT completed_working_ms FROM sessions;")); // raw-sql: elapsed data survives rollback
    database.Execute("DROP VIEW session_working_time_buckets;");
    using UrdStore reopened = database.OpenCurrent();
    SessionWorkingTime time = reopened.Snapshots.ReadPersisted(session).WorkingTime!;
    Assert.True(time.HasUnknownDuration);
    Assert.Equal(new SessionWorkingTimeBucket(SessionWorkingTimeCategory.Unattributed, null, null, 1234),
        Assert.Single(time.Breakdown!.Completed));
  }

  [Fact]
  public void Schema56PreparationMigrationRollsBackAndPreservesLegacyVisibility() {
    using var database = new TemporaryDatabase();
    Guid legacy = database.SeedPrimary();
    database.RecreateSchema(56, """
      CREATE TRIGGER session_preparation_id_reserved BEFORE INSERT ON sessions BEGIN SELECT 1; END;
      """);

    database.AssertMigrationFails(56, "session_preparation_id_reserved");
    Assert.Equal(0L, database.Scalar("SELECT COUNT(*) FROM sqlite_schema WHERE name IN ('session_preparations', 'session_preparation_closed');")); // raw-sql: creation of both schema objects rolled back
    database.Execute("DROP TRIGGER session_preparation_id_reserved;");

    using UrdStore reopened = database.OpenCurrent();
    Assert.Equal(legacy, Assert.Single(reopened.Sessions.ListPrimaryIds(null).SessionIds));
    Assert.Equal(legacy, Assert.Single(reopened.WorkspaceTabs.Read().Tabs));
    Assert.Null(reopened.Sessions.ReadPreparation(legacy));
  }
}
