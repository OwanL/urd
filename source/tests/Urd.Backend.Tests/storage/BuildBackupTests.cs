using Microsoft.Data.Sqlite;
using Urd.Backend.Tests.Support;
using Urd.Core.Storage;
using Xunit;

namespace Urd.Backend.Tests.Storage;

public sealed class BuildBackupTests {
  [Fact]
  public void BackupIncludesCommittedWalAndRemainsIndependent() {
    using var database = new TemporaryDatabase();
    using var store = TestStore.Open(database);
    using var writer = new SqliteConnection(new SqliteConnectionStringBuilder {
      DataSource = database.Path, Mode = SqliteOpenMode.ReadWrite, Pooling = false
    }.ToString());
    writer.Open(); // Keep the WAL connection open so SQLite does not checkpoint it on close.
    using SqliteCommand write = writer.CreateCommand();
    write.CommandText = "CREATE TABLE backup_probe (value TEXT NOT NULL); PRAGMA wal_checkpoint(TRUNCATE);"; // raw-sql: establish a checkpoint before the WAL-only commit
    write.ExecuteNonQuery();
    write.CommandText = "INSERT INTO backup_probe VALUES ('before');"; // raw-sql: commit data after the checkpoint
    write.ExecuteNonQuery();
    Assert.True(new FileInfo(database.Path + "-wal").Length > 0);
    string mainOnly = database.Path + ".main-only";
    File.Copy(database.Path, mainOnly);
    using (var main = new SqliteConnection(new SqliteConnectionStringBuilder {
      DataSource = mainOnly, Mode = SqliteOpenMode.ReadOnly, Pooling = false
    }.ToString())) {
      main.Open();
      using SqliteCommand count = main.CreateCommand();
      count.CommandText = "SELECT count(*) FROM backup_probe;"; // raw-sql: confirm the committed row is absent from the main file
      Assert.Equal(0L, count.ExecuteScalar());
    }

    string snapshot = Path.Combine(Path.GetDirectoryName(database.Path)!, "backup", "urd.sqlite");
    store.BackupTo(snapshot);
    write.CommandText = "INSERT INTO backup_probe VALUES ('after');"; // raw-sql: mutate source after snapshot
    write.ExecuteNonQuery();

    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
      DataSource = snapshot, Mode = SqliteOpenMode.ReadOnly, Pooling = false
    }.ToString());
    connection.Open();
    using SqliteCommand command = connection.CreateCommand();
    command.CommandText = "SELECT group_concat(value) FROM backup_probe;"; // raw-sql: observe snapshot contents independently
    Assert.Equal("before", command.ExecuteScalar());
    command.CommandText = "PRAGMA integrity_check;"; // raw-sql: verify snapshot coherence
    Assert.Equal("ok", command.ExecuteScalar());
    command.CommandText = "PRAGMA user_version;"; // raw-sql: verify snapshot schema version
    Assert.Equal((long)DatabaseSchema.CurrentVersion, command.ExecuteScalar());
    if (!OperatingSystem.IsWindows())
      Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(snapshot));
  }

  [Fact]
  public void FailedReplacementRemovesTemporaryFile() {
    using var database = new TemporaryDatabase();
    using var store = TestStore.Open(database);
    string destination = database.Path + ".backup";
    Directory.CreateDirectory(destination);
    if (OperatingSystem.IsWindows())
      Assert.Throws<UnauthorizedAccessException>(() => store.BackupTo(destination));
    else
      Assert.ThrowsAny<IOException>(() => store.BackupTo(destination));
    Assert.True(Directory.Exists(destination));
    Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(destination)!, Path.GetFileName(destination) + ".tmp.*"));

    Directory.Delete(destination);
    store.BackupTo(destination);
    Assert.True(new FileInfo(destination).Length > 0);
  }

  [Fact]
  public void BackupReplacesExistingSnapshot() {
    using var database = new TemporaryDatabase();
    using var store = TestStore.Open(database);
    string snapshot = database.Path + ".backup";
    File.WriteAllText(snapshot, "legacy backup");
    store.BackupTo(snapshot);
    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
      DataSource = snapshot, Mode = SqliteOpenMode.ReadOnly, Pooling = false
    }.ToString());
    connection.Open();
    using SqliteCommand command = connection.CreateCommand();
    command.CommandText = "PRAGMA integrity_check;"; // raw-sql: replacement is a valid SQLite database
    Assert.Equal("ok", command.ExecuteScalar());
  }
}
