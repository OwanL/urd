using Microsoft.Data.Sqlite;
using Urd.Backend.Tests.Support;
using Urd.Core.Storage;
using Xunit;

namespace Urd.Backend.Tests.Storage;

// Exercises WAL visibility and transaction ownership with an owned, file-backed database.
public sealed class DatabaseConcurrencyTests {
  private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

  [Fact]
  public async Task ReadersOverlapUncommittedWriteAndKeepTheirSnapshotAfterCommit() {
    using var fixture = new TemporaryDatabase();
    using var database = OpenDatabase(fixture);
    var updated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var commit = new ManualResetEventSlim();
    using var finishRead = new ManualResetEventSlim();
    Task writer = Task.Run(() => database.Write(transaction => {
      database.Execute(transaction, "UPDATE witness SET value = 2;");
      Assert.Equal(2, ReadValue(database, transaction));
      updated.SetResult();
      Assert.True(commit.Wait(TestTimeout * 2));
      return true;
    }));
    Task reader = Task.CompletedTask;
    Task<int>? other = null;
    try {
      await updated.Task.WaitAsync(TestTimeout);
      reader = Task.Run(() => database.Read(transaction => {
        Assert.Equal(1, ReadValue(database, transaction));
        reading.SetResult();
        Assert.True(finishRead.Wait(TestTimeout * 2));
        Assert.Equal(1, ReadValue(database, transaction));
        return true;
      }));
      await reading.Task.WaitAsync(TestTimeout);
      other = Task.Run(() => database.Read(transaction => ReadValue(database, transaction)));
      Assert.Equal(1, await other.WaitAsync(TestTimeout));

      commit.Set();
      await writer.WaitAsync(TestTimeout);
      Assert.Equal(2, database.Read(transaction => ReadValue(database, transaction)));
      finishRead.Set();
      await reader.WaitAsync(TestTimeout);
    } finally {
      commit.Set();
      finishRead.Set();
      await Task.WhenAll(writer, reader, other ?? Task.CompletedTask).ConfigureAwait(
          ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
    }
  }

  [Fact]
  public void ReadTransactionRejectsWritesAndReturnsTheConnectionAfterFailure() {
    using var fixture = new TemporaryDatabase();
    using var database = OpenDatabase(fixture);

    Assert.Throws<SqliteException>(() => database.Read(transaction =>
        database.Execute(transaction, "UPDATE witness SET value = 2;")));
    Assert.Equal(1, database.Read(transaction => ReadValue(database, transaction)));
  }

  private static int ReadValue(Database database, SqliteTransaction transaction) =>
      database.Scalar<int>(transaction, "SELECT value FROM witness;"); // raw-sql: fixture-owned snapshot witness

  private static Database OpenDatabase(TemporaryDatabase fixture) {
    fixture.Execute("PRAGMA journal_mode = WAL; CREATE TABLE witness (value INTEGER NOT NULL); INSERT INTO witness VALUES (1);");
    var writer = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = fixture.Path, Pooling = false }.ToString());
    try {
      writer.Open();
      return new(writer);
    } catch {
      writer.Dispose();
      throw;
    }
  }
}
