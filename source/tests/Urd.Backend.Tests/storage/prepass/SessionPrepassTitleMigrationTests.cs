using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.Storage;
using Xunit;

namespace Urd.Backend.Tests.Storage;

public sealed class SessionPrepassTitleMigrationTests {
  [Fact]
  public void FreshSchemaSupportsManualTitlesAndKeepsTitleConstraints() {
    using var database = new TemporaryDatabase();
    using UrdStore store = database.OpenCurrent();
    AssertNullableRunTitleSchema(database);

    Guid manualSession = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    Guid other = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    store.Prepass.RenamePrimary(manualSession, "Manual name");
    Assert.Equal("Manual name", store.Snapshots.ReadPersisted(manualSession).Title);
    database.AssertConstraintsReject(
        $"INSERT INTO session_prepass_title (session_id, run_id, title) VALUES ('{other:D}', NULL, NULL);",
        $"INSERT INTO session_prepass_title (session_id, run_id, title) VALUES ('{other:D}', NULL, 'Manual name');");
    database.AssertForeignKeysValid();
  }

  [Fact]
  public void Schema80RebuildRollsBackAndRetriesWithoutLosingExistingTitles() {
    using var database = new TemporaryDatabase();
    TitleRow alpha, beta, uncompleted;
    using (UrdStore store = TestStore.Open(database)) {
      alpha = AddTitleRow(store, "Alpha");
      beta = AddTitleRow(store, "Beta");
      uncompleted = AddTitleRow(store, null);
    }
    TitleRow[] expected = new[] { alpha, beta, uncompleted }
        .OrderBy(row => row.SessionId, StringComparer.Ordinal).ToArray();

    database.RecreateSchema(79, $$"""
      DROP INDEX one_final_title;
      UPDATE session_prepass_title SET title = 'Alpha' WHERE session_id = '{{beta.SessionId}}';
      CREATE INDEX one_final_title ON session_prepass_title(session_id);
      """);
    string legacyTable = database.SchemaSql("session_prepass_title");
    string legacyIndex = database.SchemaSql("one_final_title");
    TitleRow[] conflictingRows = ReadTitleRows(database);
    Assert.Equal(3, conflictingRows.Length);

    database.AssertMigrationFails(79, "UNIQUE constraint failed");
    Assert.Equal(legacyTable, database.SchemaSql("session_prepass_title"));
    Assert.Equal(legacyIndex, database.SchemaSql("one_final_title"));
    Assert.Equal(conflictingRows, ReadTitleRows(database));
    Assert.Null(database.SchemaObjectType("previous_session_prepass_title"));

    database.Execute($"""
      DROP INDEX one_final_title;
      UPDATE session_prepass_title SET title = 'Beta' WHERE session_id = '{beta.SessionId}';
      CREATE UNIQUE INDEX one_final_title ON session_prepass_title(title) WHERE title IS NOT NULL;
      """);
    Assert.Equal(expected, ReadTitleRows(database));

    Guid manualSession;
    using (UrdStore upgraded = database.OpenCurrent()) {
      Assert.Equal(expected, ReadTitleRows(database));
      AssertNullableRunTitleSchema(database);
      database.AssertForeignKeysValid();
      manualSession = upgraded.Sessions.CreatePrimary(Guid.NewGuid()).Id;
      upgraded.Prepass.RenamePrimary(manualSession, "Manual name");
    }

    using UrdStore reopened = database.OpenCurrent();
    Assert.Equal("Manual name", reopened.Snapshots.ReadPersisted(manualSession).Title);
    Assert.Equal(expected, ReadTitleRows(database).Where(row => row.RunId is not null));
    database.AssertForeignKeysValid();
  }

  private static TitleRow AddTitleRow(UrdStore store, string? title) {
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    ExecutionIdentity run = TranscriptWorkFixture.Begin(store, session);
    Assert.True(store.Prepass.TryClaimTitle(run));
    if (title is not null)
      Assert.Equal(title, store.Prepass.PublishTitle(run, title));
    return new(session.ToString("D"), run.ExecutionId.ToString("D"), title);
  }

  private static TitleRow[] ReadTitleRows(TemporaryDatabase database) => database.ReadRows("""
      SELECT session_id, run_id, title FROM session_prepass_title ORDER BY session_id;
      """, row => new TitleRow(row.GetString(0), row.IsDBNull(1) ? null : row.GetString(1),
        row.IsDBNull(2) ? null : row.GetString(2))).ToArray();

  private static void AssertNullableRunTitleSchema(TemporaryDatabase database) {
    database.AssertColumn("session_prepass_title", "session_id", "TEXT", required: true);
    database.AssertColumn("session_prepass_title", "run_id", "TEXT", required: false);
    database.AssertColumn("session_prepass_title", "title", "TEXT", required: false);
    Assert.Contains("session_id TEXT NOT NULL PRIMARY KEY", database.SchemaSql("session_prepass_title"), StringComparison.Ordinal);
    database.AssertPartialIndex("one_final_title", "title", "title IS NOT NULL");

    var foreignKeys = database.ReadRows("""
        SELECT "table", on_delete FROM pragma_foreign_key_list('session_prepass_title') ORDER BY "table";
        """, row => (row.GetString(0), row.GetString(1)));
    Assert.Equal(new[] { ("execution_runs", "NO ACTION"), ("sessions", "CASCADE") }, foreignKeys);
  }

  private sealed record TitleRow(string SessionId, string? RunId, string? Title);
}
