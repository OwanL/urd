using System.Text.Json;
using System.Text.Unicode;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using Urd.Core.Context;
using Urd.Core.TranscriptProjection;
using static SQLitePCL.raw;

namespace Urd.Server;

internal static class SqlQuery {
  private const int MaximumRows = 500;
  private const string OneQuery = "Expected one read-only SQLite statement.";
  private const string ReadOnly = "Only read-only queries are allowed. Writes, PRAGMA, ATTACH and extensions are disabled.";
  private const string TooLarge = "SQL result exceeds 64 KiB. Select fewer rows or shorten values with substr().";

  internal static byte[] Error(string message) => JsonSerializer.SerializeToUtf8Bytes(new { Error = message });

  internal static byte[] Run(string databasePath, string target, string query, string session, string table) {
    string? path = target switch {
      "profile" => databasePath,
      "cache" => TranscriptProjectionReader.CachePath(databasePath),
      "instructions" => InstructionResourceCatalogIndex.GetPath(databasePath),
      _ => null
    };
    if (path is null)
      return Error("Unknown SQL database. Use the profile, --cache or --instructions.");
    if (!File.Exists(path))
      return Error($"The {target} database is unavailable. SQL does not create databases.");
    if (string.IsNullOrWhiteSpace(query) || query.Contains('\0'))
      return Error(OneQuery);

    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
      DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
    }.ToString());
    try {
      connection.Open();
      if (target == "instructions")
        InstructionResourceCatalogIndex.RegisterPathIdentityCollation(connection, InstructionResourceCatalogIndex.PathNames);
      using var setup = connection.CreateCommand();
      setup.CommandText = "PRAGMA query_only=ON; PRAGMA trusted_schema=OFF; PRAGMA temp_store=MEMORY; PRAGMA user_version;";
      long version = (long)setup.ExecuteScalar()!;
      if (target == "cache")
        version = TranscriptProjectionReader.FormatterVersion;
      sqlite3 db = connection.Handle!;
      long started = Environment.TickCount64;
      sqlite3_progress_handler(db, 1000, _ => Environment.TickCount64 - started >= 750 ? 1 : 0, null);
      sqlite3_limit(db, SQLITE_LIMIT_LENGTH, 1024 * 1024);
      sqlite3_limit(db, SQLITE_LIMIT_COLUMN, 128);
      sqlite3_limit(db, SQLITE_LIMIT_EXPR_DEPTH, 100);
      sqlite3_limit(db, SQLITE_LIMIT_VDBE_OP, 50_000);
      sqlite3_limit(db, SQLITE_LIMIT_VARIABLE_NUMBER, 16);
      if (sqlite3_set_authorizer(db, Authorize, null) != SQLITE_OK)
        return Error("Could not enforce read-only SQL.");
      return Execute(db, query, session, table, version);
    } catch (SqliteException failure) {
      return Error(failure.SqliteErrorCode is SQLITE_LOCKED or SQLITE_BUSY
          ? $"The {target} database is locked." : $"Could not open the {target} database (SQLite {failure.SqliteErrorCode}).");
    }
  }

  private static int Authorize(object state, int action, string first, string second, string database, string source) => action switch {
    SQLITE_READ or SQLITE_SELECT or SQLITE_RECURSIVE => SQLITE_OK,
    SQLITE_FUNCTION when second.ToLowerInvariant() is not ("load_extension" or "fts3_tokenizer" or "writefile" or "readfile") => SQLITE_OK,
    _ => SQLITE_DENY
  };

  private static byte[] Execute(sqlite3 db, string query, string session, string table, long version) {
    int status = sqlite3_prepare_v2(db, query, out var statement, out string tail);
    using (statement) {
      if (status != SQLITE_OK)
        return Failure(db, status);
      if (statement.IsInvalid)
        return Error(OneQuery);
      if (sqlite3_stmt_readonly(statement) == 0)
        return Error(ReadOnly);
      if (!string.IsNullOrWhiteSpace(tail)) {
        status = sqlite3_prepare_v2(db, tail, out var extra);
        using (extra)
          if (status != SQLITE_OK || !extra.IsInvalid)
            return Error(OneQuery);
      }
      for (int i = 1; i <= sqlite3_bind_parameter_count(statement); i++) {
        string? parameter = sqlite3_bind_parameter_name(statement, i).utf8_to_string();
        if (parameter == "$session" && !Guid.TryParseExact(session, "D", out _))
          return Error("$session requires a Urd Bash session for the selected profile.");
        if (parameter != "$session" && !(parameter == "$table" && table.Length > 0))
          return Error("Unbound SQL parameter. Only $session is available in queries.");
        status = sqlite3_bind_text(statement, i, parameter == "$session" ? session : table);
        if (status != SQLITE_OK)
          return Failure(db, status);
      }
      return Rows(db, statement, version, table);
    }
  }

  private static byte[] Rows(sqlite3 db, sqlite3_stmt statement, long version, string table) {
    using var buffer = new MemoryStream();
    using var json = new Utf8JsonWriter(buffer);
    json.WriteStartObject();
    json.WriteNumber("Version", version);
    json.WriteStartArray("Columns");
    int columns = sqlite3_column_count(statement);
    for (int i = 0; i < columns; i++) {
      json.WriteStringValue(sqlite3_column_name(statement, i).utf8_to_string());
      if (json.BytesPending + json.BytesCommitted > ProfileDiscovery.MaximumResponse)
        return Error(TooLarge);
    }
    json.WriteEndArray();
    json.WriteStartArray("Rows");
    int count = 0, status;
    while ((status = sqlite3_step(statement)) == SQLITE_ROW) {
      if (++count > MaximumRows)
        return Error("Query returned more than 500 rows. Use LIMIT or a narrower filter.");
      json.WriteStartArray();
      for (int i = 0; i < columns; i++) {
        switch (sqlite3_column_type(statement, i)) {
          case SQLITE_NULL: json.WriteNullValue(); break;
          case SQLITE_INTEGER: json.WriteNumberValue(sqlite3_column_int64(statement, i)); break;
          case SQLITE_FLOAT:
            double value = sqlite3_column_double(statement, i);
            if (!double.IsFinite(value))
              return Error("JSON cannot represent an infinite number. Cast the value to TEXT.");
            json.WriteNumberValue(value);
            break;
          case SQLITE_TEXT:
            var text = sqlite3_column_blob(statement, i);
            if (!Utf8.IsValid(text))
              return Error("Invalid UTF-8 in SQL text. Cast the value to BLOB to read its bytes.");
            json.WriteStringValue(text);
            break;
          case SQLITE_BLOB:
            json.WriteStartObject();
            json.WriteBase64String("Base64", sqlite3_column_blob(statement, i));
            json.WriteEndObject();
            break;
        }
        if (json.BytesPending + json.BytesCommitted > ProfileDiscovery.MaximumResponse)
          return Error(TooLarge);
      }
      json.WriteEndArray();
    }
    if (status != SQLITE_DONE)
      return Failure(db, status);
    if (table.Length > 0 && count == 0)
      return Error("No table or view with that name exists in the selected database.");
    json.WriteEndArray();
    json.WriteEndObject();
    json.Flush();
    return buffer.Length <= ProfileDiscovery.MaximumResponse ? buffer.ToArray() : Error(TooLarge);
  }

  private static byte[] Failure(sqlite3 db, int status) => Error((status & 0xff) switch {
    SQLITE_AUTH or SQLITE_READONLY => ReadOnly,
    SQLITE_BUSY or SQLITE_LOCKED => "The selected database is locked.",
    SQLITE_TOOBIG => "SQLite value or row exceeds 1 MiB. Use substr() to read part of it.",
    SQLITE_NOMEM => "Query exceeded the SQLite memory or complexity limit.",
    SQLITE_INTERRUPT => "SQL query exceeded the 750 ms execution limit.",
    SQLITE_ERROR => QueryError(sqlite3_errmsg(db).utf8_to_string()),
    _ => $"Could not run the read-only query (SQLite {status})."
  });

  private static string QueryError(string message) {
    if (message.StartsWith("not authorized", StringComparison.Ordinal))
      return ReadOnly;
    if (message.StartsWith("no such table:", StringComparison.Ordinal))
      return "No such table or view in the selected database. Check --tables. Only read-only queries are allowed.";
    // SQLite diagnostics can quote tokens from private stdin. Return only known, fixed messages.
    if (message.EndsWith(": syntax error", StringComparison.Ordinal) || message == "incomplete input")
      return "SQL syntax error. Check the read-only query.";
    if (message.StartsWith("no such column:", StringComparison.Ordinal))
      return "No such column. Check --schema for the selected database.";
    return "Invalid read-only query. Check the syntax and selected database schema.";
  }
}
