using Microsoft.Data.Sqlite;

namespace Urd.Backend.Tests.Support;

// Isolated SQLite file in a temp directory, with raw SQL helpers for test setup and checks.
internal sealed class TemporaryDatabase : IDisposable {
  internal const long CurrentSchemaVersion = 74;
  private readonly string directory;

  internal TemporaryDatabase(string directoryPrefix = "urd-identity-tests") {
    directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"{directoryPrefix}-{Guid.NewGuid():N}");
    Directory.CreateDirectory(directory);
    Path = System.IO.Path.Combine(directory, "urd.sqlite");
  }

  internal string Path { get; }

  internal void Execute(string sql) {
    using SqliteConnection connection = OpenConnection();
    using SqliteCommand command = connection.CreateCommand();
    command.CommandText = sql;
    command.ExecuteNonQuery();
  }

  internal object? Scalar(string sql) {
    using SqliteConnection connection = OpenConnection();
    using SqliteCommand command = connection.CreateCommand();
    command.CommandText = sql;
    return command.ExecuteScalar();
  }

  internal List<T> ReadRows<T>(string sql, Func<SqliteDataReader, T> map) {
    using SqliteConnection connection = OpenReadOnlyConnection();
    using SqliteCommand command = connection.CreateCommand();
    command.CommandText = sql;
    using SqliteDataReader reader = command.ExecuteReader();
    var rows = new List<T>();
    while (reader.Read())
      rows.Add(map(reader));
    return rows;
  }

  internal string[] ExplainQueryPlan(string sql, params (string Name, object Value)[] parameters) {
    using SqliteConnection connection = OpenReadOnlyConnection();
    using SqliteCommand command = connection.CreateCommand();
    command.CommandText = "EXPLAIN QUERY PLAN " + sql;
    foreach ((string name, object value) in parameters)
      command.Parameters.AddWithValue(name, value is Guid id ? id.ToString("D") : value);
    using SqliteDataReader reader = command.ExecuteReader();
    var steps = new List<string>();
    while (reader.Read())
      steps.Add(reader.GetString(3));
    return [.. steps];
  }

  // Opens a read-only connection for the shared Stored* evidence readers.
  internal SqliteConnection OpenReadOnlyConnection() => OpenConnection(SqliteOpenMode.ReadOnly);

  // Removes schema 68 and later additions before reconstructing an older fixture.
  internal void RemovePromptQueueSchema() {
    RemoveInterruptResumeSchema();
    Execute("DROP TABLE IF EXISTS prompt_queue; DROP TABLE IF EXISTS closed_session_daily_counts;");
  }

  internal void RemoveInterruptResumeSchema() {
    RemoveProfileSecretSchema();
    Execute("DROP INDEX IF EXISTS execution_pauses_resume_operation;");
    if (Scalar("SELECT 1 FROM pragma_table_info('execution_pauses') WHERE name = 'resume_operation_id';") is not null)
      Execute("ALTER TABLE execution_pauses DROP COLUMN resume_operation_id;");
    if (Scalar("SELECT 1 FROM pragma_table_info('execution_resume_receipts') WHERE name = 'expected_interrupt_id';") is not null)
      Execute("ALTER TABLE execution_resume_receipts DROP COLUMN expected_interrupt_id;");
  }

  // Removes the key backend discriminator before reconstructing a schema 72 fixture.
  internal void RemoveProfileKeyBackend() {
    if (Scalar("SELECT 1 FROM pragma_table_info('profile_key_binding') WHERE name = 'backend';") is not null)
      Execute("ALTER TABLE profile_key_binding DROP COLUMN backend;");
  }

  internal void RemoveProfileSecretSchema() {
    RemoveOperationInterruptSchema();
    Execute("DROP TABLE IF EXISTS profile_key_binding;");
    if (Scalar("SELECT 1 FROM pragma_table_info('provider_connections') WHERE name = 'credentials_protected';") is not null)
      Execute("ALTER TABLE provider_connections DROP COLUMN credentials_protected;");
  }

  internal void RemoveOperationInterruptSchema() {
    RemoveProfileKeyBackend();
    Execute("""
        DROP TABLE IF EXISTS prompt_queue_control;
        DROP TABLE IF EXISTS prompt_queue_resumes;
        DROP TABLE IF EXISTS session_input_generations;
        DROP TABLE IF EXISTS session_operation_interrupts;
        """);
  }

  // Removes dimensions before reconstructing a schema 64 or earlier fixture.
  internal void RemoveMarkdownImageDimensions() {
    if (Scalar("SELECT 1 FROM pragma_table_info('markdown_images') WHERE name = 'width';") is not null)
      Execute("ALTER TABLE markdown_images DROP COLUMN width;");
    if (Scalar("SELECT 1 FROM pragma_table_info('markdown_images') WHERE name = 'height';") is not null)
      Execute("ALTER TABLE markdown_images DROP COLUMN height;");
  }

  // Removes derived usage data before reconstructing a schema 63 or earlier fixture.
  internal void RemoveUsageRollupSchema() => Execute("""
      DROP TRIGGER IF EXISTS usage_rollup_insert;
      DROP TRIGGER IF EXISTS usage_rollup_immutable_attribution;
      DROP TRIGGER IF EXISTS usage_rollup_update;
      DROP TRIGGER IF EXISTS usage_rollup_delete;
      DROP TRIGGER IF EXISTS usage_rollup_attach;
      DROP TABLE IF EXISTS session_usage_rollups;
      """);

  // Removes current fold facts and timing before reconstructing a schema 60 or earlier fixture.
  internal void RemoveFoldSchema() {
    Execute("DROP TABLE IF EXISTS transcript_fold_positions; DROP TABLE IF EXISTS transcript_folds;");
    if (Scalar("SELECT 1 FROM pragma_table_info('execution_runs') WHERE name = 'working_ms';") is not null)
      Execute("ALTER TABLE execution_runs DROP COLUMN working_ms;");
  }

  // Simulates history advanced by a peer store, for stale-revision fencing tests.
  internal void ForceHistoryRevision(long revision) =>
      Execute($"UPDATE sessions SET history_revision = {revision};");

  public void Dispose() => Directory.Delete(directory, recursive: true);

  private SqliteConnection OpenConnection(SqliteOpenMode mode = SqliteOpenMode.ReadWriteCreate) {
    var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
      DataSource = Path,
      Pooling = false,
      Mode = mode
    }.ToString());
    try {
      connection.Open();
      return connection;
    } catch {
      connection.Dispose();
      throw;
    }
  }
}
