using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Urd.Core.Storage;

// Owns SQLite transaction lifetimes: one serialized writer and independent WAL snapshots.
internal sealed class Database : IDisposable {
  private readonly SqliteConnection writer;
  private readonly DatabaseReadPool readers;
  private readonly object writerGate = new();
  private bool disposed;

  internal Database(SqliteConnection writer) {
    this.writer = writer;
    readers = new(new SqliteConnectionStringBuilder {
      DataSource = writer.DataSource,
      Mode = SqliteOpenMode.ReadOnly,
      Pooling = false,
      ForeignKeys = true,
      DefaultTimeout = writer.DefaultTimeout
    }.ToString());
  }

  internal T Write<T>(Func<SqliteTransaction, T> operation) =>
      RunWithWriterLock(() => RunInTransaction(writer, operation, deferred: false));

  // Ensure the binding survives power loss before treating its vault slot as committed.
  internal T WriteDurably<T>(Func<SqliteTransaction, T> operation) => RunWithWriterLock(() => {
    Execute(null, "PRAGMA synchronous = FULL;");
    try {
      return RunInTransaction(writer, operation, deferred: false);
    } finally {
      Execute(null, "PRAGMA synchronous = NORMAL;");
    }
  });

  internal T Read<T>(Func<SqliteTransaction, T> operation) =>
      readers.Use(connection => RunInTransaction(connection, operation, deferred: true));

  internal void BackupTo(string destinationPath) => RunWithWriterLock(() => {
    Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
    string temporaryPath = destinationPath + ".tmp." + Guid.NewGuid().ToString("N");
    try {
      var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
      if (!OperatingSystem.IsWindows())
        options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
      new FileStream(temporaryPath, options).Dispose();
      using (var destination = new SqliteConnection(new SqliteConnectionStringBuilder {
        DataSource = temporaryPath, Mode = SqliteOpenMode.ReadWrite, Pooling = false
      }.ToString())) {
        destination.Open();
        writer.BackupDatabase(destination);
        destination.Close();
        SqliteConnection.ClearPool(destination);
      }
      if (!OperatingSystem.IsWindows())
        File.SetUnixFileMode(temporaryPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
      File.Move(temporaryPath, destinationPath, overwrite: true);
    } finally {
      File.Delete(temporaryPath);
    }
    return 0;
  });

  // Use only for work that must remain ordered with writes, including associated memory or files.
  internal T RunWithWriterLock<T>(Func<T> operation) {
    lock (writerGate) {
      ObjectDisposedException.ThrowIf(disposed, this);
      return operation();
    }
  }

  internal SqliteCommand Command(
      SqliteTransaction? transaction, string sql, params (string Name, object? Value)[] parameters) {
    SqliteConnection connection = transaction is null ? WriterUnderLock()
        : transaction.Connection ?? throw new InvalidOperationException("The transaction has ended.");
    SqliteCommand command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = sql;
    command.Parameters.AddRange(parameters.Select(parameter => new SqliteParameter(parameter.Name,
        parameter.Value is Guid id ? id.ToString("D") : parameter.Value ?? DBNull.Value)));

    return command;
  }

  internal int Execute(SqliteTransaction? transaction, string sql, params (string Name, object? Value)[] parameters) {
    using SqliteCommand command = Command(transaction, sql, parameters);
    return command.ExecuteNonQuery();
  }

  internal T Scalar<T>(SqliteTransaction? transaction, string sql, params (string Name, object? Value)[] parameters) {
    using SqliteCommand command = Command(transaction, sql, parameters);
    object? value = command.ExecuteScalar();
    return value is null or DBNull ? default!
        : (T)Convert.ChangeType(value, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T), CultureInfo.InvariantCulture);
  }

  internal List<T> Query<T>(SqliteTransaction? transaction, string sql, Func<SqliteDataReader, T> readRow,
      params (string Name, object? Value)[] parameters) {
    using SqliteCommand command = Command(transaction, sql, parameters);
    using SqliteDataReader reader = command.ExecuteReader();
    List<T> rows = [];
    while (reader.Read())
      rows.Add(readRow(reader));
    return rows;
  }

  internal T? QuerySingleOrDefault<T>(SqliteTransaction? transaction, string sql, Func<SqliteDataReader, T> readRow,
      params (string Name, object? Value)[] parameters) {
    using SqliteCommand command = Command(transaction, sql, parameters);
    using SqliteDataReader reader = command.ExecuteReader();
    return reader.Read() ? readRow(reader) : default;
  }

  public void Dispose() {
    lock (writerGate) {
      if (disposed)
        return;
      disposed = true;
    }

    try {
      readers.Dispose();
    } finally {
      writer.Dispose();
    }
  }

  private SqliteConnection WriterUnderLock() {
    if (!Monitor.IsEntered(writerGate))
      throw new InvalidOperationException("A command without a transaction requires the writer lock.");
    return writer;
  }

  private static T RunInTransaction<T>(SqliteConnection connection, Func<SqliteTransaction, T> operation, bool deferred) {
    using SqliteTransaction transaction = connection.BeginTransaction(deferred);
    T result = operation(transaction);
    transaction.Commit();
    return result;
  }
}
