using Microsoft.Data.Sqlite;

namespace Urd.Core.Storage;

// Stores the host's primary-session order and pinned prefix together.
public sealed class WorkspaceTabStorage {
  private readonly Database database;

  internal WorkspaceTabStorage(Database database) => this.database = database;

  public WorkspaceTabSnapshot Read() => database.Read(Read);

  public WorkspaceTabResult Update(long revision, Guid sessionId, bool? pinned, Guid? beforeId) => database.Write<WorkspaceTabResult>(transaction => {
    WorkspaceTabSnapshot current = Read(transaction);
    var tabs = current.Tabs.ToList();
    int index = tabs.IndexOf(sessionId);
    if (current.Revision != revision || index < 0 || (pinned is null && beforeId is { } anchor && !tabs.Contains(anchor)))
      return new(current, true, false);

    int count = current.PinnedCount;
    if (pinned is { } shouldPin) {
      if (shouldPin == (index < count))
        return new(current, false, false);
      tabs.RemoveAt(index);
      int nextCount = count + (shouldPin ? 1 : -1);
      tabs.Insert(Math.Min(count, nextCount), sessionId);
      count = nextCount;
    } else {
      if (beforeId == sessionId)
        return new(current, false, false);
      tabs.RemoveAt(index);
      int requested = beforeId is null ? tabs.Count : tabs.IndexOf(beforeId.Value);
      int destination = index < count ? Math.Min(requested, count - 1) : Math.Max(requested, count);
      if (destination == index)
        return new(current, false, false);
      tabs.Insert(destination, sessionId);
    }

    database.Execute(transaction, "DELETE FROM workspace_tabs;");
    using SqliteCommand insert = database.Command(transaction,
        "INSERT INTO workspace_tabs (session_id, position, pinned) VALUES ($id, $position, $pinned);",
        ("$id", ""), ("$position", 0), ("$pinned", 0));
    insert.Prepare();
    for (int i = 0; i < tabs.Count; i++) {
      insert.Parameters["$id"].Value = tabs[i].ToString("D");
      insert.Parameters["$position"].Value = i;
      insert.Parameters["$pinned"].Value = i < count ? 1 : 0;
      insert.ExecuteNonQuery();
    }
    database.Execute(transaction, "UPDATE workspace_tab_revision SET revision = revision + 1 WHERE singleton = 1;");
    return new(new WorkspaceTabSnapshot(current.Revision + 1, tabs, count), false, true);
  });

  private WorkspaceTabSnapshot Read(SqliteTransaction transaction) {
    long revision = database.Scalar<long>(transaction, "SELECT revision FROM workspace_tab_revision WHERE singleton = 1;");
    // Unarranged visible primaries append in creation ordinal order. Preparations have no ordinal until acceptance.
    var rows = database.Query(transaction, """
        SELECT s.session_id, COALESCE(w.pinned, 0)
        FROM session_creation c JOIN sessions s ON s.session_id = c.session_id
        LEFT JOIN workspace_tabs w ON w.session_id = s.session_id
        WHERE s.kind = 0
        ORDER BY CASE WHEN w.session_id IS NULL THEN 1 ELSE 0 END, w.position, c.ordinal;
        """, reader => (Id: Guid.Parse(reader.GetString(0)), Pinned: reader.GetInt64(1) != 0));
    return new(revision, rows.Select(row => row.Id).ToArray(), rows.Count(row => row.Pinned));
  }
}
