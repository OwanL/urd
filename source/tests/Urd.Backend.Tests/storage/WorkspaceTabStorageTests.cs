using Microsoft.Data.Sqlite;
using Urd.Backend.Tests.Support;
using Urd.Core.Storage;
using Xunit;

namespace Urd.Backend.Tests.Storage;

public sealed class WorkspaceTabStorageTests {
  [Fact]
  public void LayoutPersistsAndRejectsStaleOrMissingReferences() {
    using var database = new TemporaryDatabase();
    Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid(), d = Guid.NewGuid();
    using (UrdStore store = UrdStore.Open(database.Path)) {
      store.Sessions.CreatePrimary(a);
      store.Sessions.CreatePrimary(b);
      store.Sessions.CreatePrimary(c);
      store.Sessions.CreateSubagent(Guid.NewGuid(), a, "call");
      database.Execute($"UPDATE sessions SET snoozed_until_ms = 9999999999999 WHERE session_id = '{b:D}';"); // raw-sql: include a snoozed anchor
      Assert.Equal(new[] { a, b, c }, store.WorkspaceTabs.Read().Tabs);
      WorkspaceTabResult pin = store.WorkspaceTabs.Update(0, b, true, null);
      Assert.Equal(new[] { b, a, c }, pin.Snapshot.Tabs);
      Assert.Equal(1, pin.Snapshot.PinnedCount);
      Assert.True(store.WorkspaceTabs.Update(0, a, true, null).Conflict);
      Assert.False(store.WorkspaceTabs.Update(1, b, true, null).Changed);
      WorkspaceTabResult clamp = store.WorkspaceTabs.Update(1, c, null, b);
      Assert.Equal(new[] { b, c, a }, clamp.Snapshot.Tabs);
      Assert.Equal(2, clamp.Snapshot.Revision);
      Assert.True(store.WorkspaceTabs.Update(2, a, null, Guid.NewGuid()).Conflict);
      store.Sessions.CreatePrimary(d);
      Assert.Equal(new[] { b, c, a, d }, store.WorkspaceTabs.Read().Tabs);
    }
    using UrdStore reopened = UrdStore.Open(database.Path);
    Assert.Equal(new[] { b, c, a, d }, reopened.WorkspaceTabs.Read().Tabs);
    Assert.Equal(2, reopened.WorkspaceTabs.Read().Revision);
  }

  [Fact]
  public void AFinishedTabAppendsPastNewTabsWithoutMovingPinnedOrSnoozedTabs() {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    Guid pinned = Guid.NewGuid(), finished = Guid.NewGuid(), snoozed = Guid.NewGuid();
    Guid newer = Guid.NewGuid(), newest = Guid.NewGuid();
    foreach (Guid session in new[] { pinned, finished, snoozed })
      store.Sessions.CreatePrimary(session);
    store.WorkspaceTabs.Update(0, pinned, true, null);
    store.Sessions.CreatePrimary(newer);
    store.Sessions.CreatePrimary(newest);
    store.Sessions.SetSnoozedUntil(snoozed, DateTimeOffset.UtcNow.AddDays(1));

    Assert.Null(store.WorkspaceTabs.ReturnToEnd(pinned));
    Assert.Null(store.WorkspaceTabs.ReturnToEnd(snoozed));
    Assert.Null(store.WorkspaceTabs.ReturnToEnd(newest));
    Assert.Equal(2L, store.WorkspaceTabs.ReturnToEnd(finished));
    WorkspaceTabSnapshot result = store.WorkspaceTabs.Read();
    Assert.Equal(new[] { pinned, snoozed, newer, newest, finished }, result.Tabs);
    Assert.Equal(1, result.PinnedCount);
  }

  [Fact]
  public void FailedWriteRollsBackLayoutAndRevision() {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    Guid a = Guid.NewGuid(), b = Guid.NewGuid();
    store.Sessions.CreatePrimary(a);
    store.Sessions.CreatePrimary(b);
    database.Execute("CREATE TRIGGER fail_layout BEFORE UPDATE ON workspace_tab_revision BEGIN SELECT RAISE(ABORT, 'test'); END;"); // raw-sql: inject a failure after layout writes
    Assert.Throws<SqliteException>(() => store.WorkspaceTabs.Update(0, b, true, null));
    Assert.Throws<SqliteException>(() => store.WorkspaceTabs.ReturnToEnd(a));
    Assert.Equal(new[] { a, b }, store.WorkspaceTabs.Read().Tabs);
    Assert.Equal(0, store.WorkspaceTabs.Read().Revision);
    Assert.Equal(0L, database.Scalar("SELECT COUNT(*) FROM workspace_tabs;")); // raw-sql: verify rollback
  }

  [Fact]
  public void UpgradeFailureRollsBackAndCanBeRetried() {
    using var database = new TemporaryDatabase();
    Guid session = Guid.NewGuid();
    using (UrdStore store = UrdStore.Open(database.Path))
      store.Sessions.CreatePrimary(session);
    database.RemoveMarkdownImageDimensions();
    database.RemovePromptQueueSchema();
    database.RemoveUsageRollupSchema();
    database.RemoveFoldSchema();
    database.Execute("""
      ALTER TABLE preferences DROP COLUMN hidden_models_json;
      ALTER TABLE preferences DROP COLUMN ui_preferences_json;
      DROP TRIGGER session_preparation_closed;
      DROP TRIGGER session_preparation_id_reserved;
      DROP TABLE session_preparations;
      DROP TABLE session_working_time_buckets;
      DROP TABLE auxiliary_preview_checkpoints;
      DROP TRIGGER execution_run_id_not_reserved;
      DROP TABLE execution_resume_receipts;
      DROP TABLE execution_pauses;
      DROP TABLE workspace_tabs;
      DROP TABLE workspace_tab_revision;
      DROP INDEX execution_messages_run_history_order;
      CREATE VIEW workspace_tabs AS SELECT 1;
      PRAGMA user_version = 51;
      """); // raw-sql: recreate schema 51 with a migration conflict
    Assert.Throws<SqliteException>(() => UrdStore.Open(database.Path));
    Assert.Equal(51L, database.Scalar("PRAGMA user_version;")); // raw-sql: failed upgrade retains version
    Assert.Equal(0L, database.Scalar("SELECT COUNT(*) FROM sqlite_schema WHERE name = 'workspace_tab_revision';")); // raw-sql: failed upgrade rolls back
    database.Execute("DROP VIEW workspace_tabs;"); // raw-sql: permit retry
    using UrdStore upgraded = UrdStore.Open(database.Path);
    Assert.Equal(new[] { session }, upgraded.WorkspaceTabs.Read().Tabs);
    Assert.Equal(TemporaryDatabase.CurrentSchemaVersion, database.Scalar("PRAGMA user_version;")); // raw-sql: retry advances version
  }
}
