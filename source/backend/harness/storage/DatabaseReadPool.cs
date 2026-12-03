using Microsoft.Data.Sqlite;

namespace Urd.Core.Storage;

// Lazily opens up to four private SQLite readers and drains their leases before closing them.
internal sealed class DatabaseReadPool(string connectionString) : IDisposable {
  private const int Capacity = 4;
  private readonly object gate = new();
  private readonly Stack<SqliteConnection> idle = new(Capacity);
  private int leased;
  private bool disposed;

  internal T Use<T>(Func<SqliteConnection, T> operation) {
    SqliteConnection? connection = Rent();
    try {
      connection ??= Open();
      return operation(connection);
    } finally {
      lock (gate) {
        if (connection is not null)
          idle.Push(connection);
        leased--;
        if (!disposed)
          Monitor.Pulse(gate);
        else if (leased == 0)
          Monitor.PulseAll(gate);
      }
    }
  }

  private SqliteConnection? Rent() {
    lock (gate) {
      while (!disposed && leased == Capacity)
        Monitor.Wait(gate);
      ObjectDisposedException.ThrowIf(disposed, this);
      leased++;
      return idle.Count == 0 ? null : idle.Pop();
    }
  }

  private SqliteConnection Open() {
    var connection = new SqliteConnection(connectionString);
    try {
      connection.Open();
      using SqliteCommand command = connection.CreateCommand();
      command.CommandText = "PRAGMA query_only = ON;";
      command.ExecuteNonQuery();
      return connection;
    } catch {
      connection.Dispose();
      throw;
    }
  }

  public void Dispose() {
    lock (gate) {
      disposed = true;
      Monitor.PulseAll(gate);
      while (leased != 0)
        Monitor.Wait(gate);
      while (idle.TryPop(out SqliteConnection? connection))
        connection.Dispose();
    }
  }
}
