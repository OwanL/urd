using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class SqlQueryTests {
  [Fact]
  public void RefusesChangesBeforeSteppingAnyStatement() {
    using var profile = new TemporaryDatabase();
    profile.Execute("CREATE TABLE sample(value TEXT); INSERT INTO sample VALUES ('unchanged');");
    string attached = profile.Path + ".other";
    string[] rejected = [
      "UPDATE sample SET value = 'new'", "WITH c AS (SELECT 1) DELETE FROM sample",
      "DROP TABLE sample", "CREATE TEMP TABLE x (a)", "BEGIN", "COMMIT", "DETACH main", "PRAGMA query_only = OFF",
      "PRAGMA wal_checkpoint", "SELECT load_extension('invalid')", $"ATTACH '{attached}' AS attached",
      $"VACUUM INTO '{attached}'", "SELECT 1; DELETE FROM sample", "SELECT 1; /* next */ SELECT 2",
      "-- empty", "SELECT 1\0; SELECT 2", "SELECT $unknown", "SELECT $session"
    ];
    foreach (string sql in rejected)
      Assert.True(Query(profile, sql).TryGetProperty("Error", out _), sql);
    Assert.False(File.Exists(attached));
    Assert.Equal(1L, profile.Scalar("SELECT count(*) FROM sqlite_schema")); // raw-sql: verify no schema side effects independently
    Assert.Contains("read-only", Query(profile, "DELETE FROM sample").GetProperty("Error").GetString(), StringComparison.Ordinal);
    Assert.Contains("read-only", Query(profile, "INSERT INTO missing VALUES(1)").GetProperty("Error").GetString(), StringComparison.Ordinal);
    JsonElement after = Query(profile, "SELECT value FROM sample WHERE ';' = ';'; -- end");
    Assert.Equal("unchanged", Assert.Single(after.GetProperty("Rows").EnumerateArray())[0].GetString());
  }

  [Fact]
  public void PreservesColumnOrderAndSqliteTypesEvenWithDuplicateLabels() {
    using var profile = new TemporaryDatabase();
    profile.Execute("CREATE TABLE sample(value);");
    JsonElement result = Query(profile, "SELECT NULL AS x, -23 AS x, 0.5, X'00FF', '🐦' || char(0, 27) AS y");
    Assert.Equal("x", result.GetProperty("Columns")[0].GetString());
    Assert.Equal("x", result.GetProperty("Columns")[1].GetString());
    JsonElement row = result.GetProperty("Rows")[0];
    Assert.Equal(JsonValueKind.Null, row[0].ValueKind);
    Assert.Equal(-23, row[1].GetInt32());
    Assert.Equal(0.5, row[2].GetDouble());
    Assert.Equal(new byte[] { 0, 255 }, row[3].GetProperty("Base64").GetBytesFromBase64());
    Assert.Equal("🐦\0\u001b", row[4].GetString());
  }

  [Fact]
  public void LimitErrorsReturnNoPartialRowsAndReleaseTheReader() {
    using var profile = new TemporaryDatabase();
    profile.Execute("PRAGMA journal_mode=WAL; CREATE TABLE sample(value);");
    const string numbers = "WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM n WHERE x<501) SELECT x FROM n";
    Assert.Equal(500, Query(profile, numbers + " LIMIT 500").GetProperty("Rows").GetArrayLength());
    Assert.Contains("500 rows", Error(numbers), StringComparison.Ordinal);
    // Test SQLite's budget without racing the worker's separate process startup deadline.
    const string slow = "WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM n WHERE x<100000000) SELECT sum(x) FROM n";
    Assert.Contains("execution limit", Error(slow), StringComparison.Ordinal);
    Assert.Contains("64 KiB", Error("SELECT zeroblob(50000)"), StringComparison.Ordinal);
    Assert.Contains("1 MiB", Error("SELECT randomblob(2000000)"), StringComparison.Ordinal);
    Assert.Contains("infinite", Error("SELECT 1e999"), StringComparison.Ordinal);
    Assert.Contains("UTF-8", Error("SELECT CAST(x'FF' AS TEXT)"), StringComparison.Ordinal);
    Assert.DoesNotContain('\u001b', Error("SELECT \"\u001b[31m\" FROM empty"));
    profile.Execute("INSERT INTO sample VALUES (42)");
    Assert.Equal(42, Query(profile, "SELECT value FROM sample").GetProperty("Rows")[0][0].GetInt32());

    string Error(string sql) => Query(profile, sql).GetProperty("Error").GetString()!;
  }

  private static JsonElement Query(TemporaryDatabase profile, string sql) =>
      JsonSerializer.Deserialize<JsonElement>(SqlQuery.Run(profile.Path, "profile", sql, "", ""));
}
