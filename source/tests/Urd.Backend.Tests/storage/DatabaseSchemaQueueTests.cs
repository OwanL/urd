using Urd.Backend.Tests.Support;
using Urd.Core.Storage;
using Xunit;

namespace Urd.Backend.Tests.Storage;

public sealed class DatabaseSchemaQueueTests {
  [Fact]
  public void Schema67PromptQueueMigrationRollsBackAndRetries() {
    using var database = new TemporaryDatabase();
    database.Seed();
    database.RecreateSchema(67, "CREATE VIEW prompt_queue_order AS SELECT 1;");
    database.AssertMigrationFails(67, "prompt_queue_order");
    Assert.Null(database.SchemaObjectType("prompt_queue"));

    database.Execute("DROP VIEW prompt_queue_order;");
    using UrdStore upgraded = database.OpenCurrent();
    Assert.Equal("table", database.SchemaObjectType("prompt_queue"));
    Assert.Equal("index", database.SchemaObjectType("prompt_queue_order"));
  }

  [Fact]
  public void Schema68DailyCountsMigrationRetriesWithoutBackfill() {
    using var database = new TemporaryDatabase();
    Guid session = database.SeedPrimary();
    database.RecreateSchema(68, """
      INSERT INTO closed_session_usage (session_id, first_started_at, last_started_at, cost_nano_usd,
          requests, estimated_requests, unknown_requests, errors)
      VALUES ('old-closed-session', '2026-12-07', '2026-12-07', 0, 1, 0, 0, 0);
      CREATE VIEW closed_session_daily_counts AS SELECT 1;
      """);

    database.AssertMigrationFails(68, "closed_session_daily_counts");
    Assert.Equal(session.ToString("D"), database.Scalar("SELECT session_id FROM sessions;")); // raw-sql: rollback preserves the session
    database.Execute("DROP VIEW closed_session_daily_counts;");

    using UrdStore upgraded = database.OpenCurrent();
    Assert.Equal(session, Assert.Single(upgraded.Sessions.ListPrimaryIds(null).SessionIds));
    Assert.Equal(0L, database.Scalar("SELECT COUNT(*) FROM closed_session_daily_counts;")); // raw-sql: do not backfill
    Assert.Equal("old-closed-session", database.Scalar("SELECT session_id FROM closed_session_usage;")); // raw-sql: prior usage is retained
    database.Execute("INSERT INTO closed_session_daily_counts VALUES ('2026-12-07', 0);");
    database.AssertConstraintsReject(
        "INSERT INTO closed_session_daily_counts VALUES ('2026-12-07', 1);",
        "INSERT INTO closed_session_daily_counts VALUES ('2026-12-08', -1);",
        "INSERT INTO closed_session_daily_counts VALUES ('2026-12-08', NULL);",
        "INSERT INTO closed_session_daily_counts VALUES (NULL, 1);");
  }
}
