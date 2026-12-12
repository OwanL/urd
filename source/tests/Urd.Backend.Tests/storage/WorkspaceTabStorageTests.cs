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
    using (UrdStore store = TestStore.Open(database)) {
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
    using UrdStore store = TestStore.Open(database);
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
    using UrdStore store = TestStore.Open(database);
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
    Guid session = database.SeedPrimary();
    database.RecreateSchema(51, "CREATE VIEW workspace_tabs AS SELECT 1;");
    database.AssertMigrationFails(51, "workspace_tabs");
    Assert.Null(database.SchemaObjectType("workspace_tab_revision"));

    database.Execute("DROP VIEW workspace_tabs;");
    using UrdStore upgraded = database.OpenCurrent();
    Assert.Equal(new[] { session }, upgraded.WorkspaceTabs.Read().Tabs);
  }
}
