using System.Text.Json;
using Microsoft.Data.Sqlite;
using Urd.Backend.Tests.Support;
using Urd.Core.Context;
using Urd.Core.TranscriptProjection;
using Urd.Core.TranscriptProjection.Cache;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class SqlCacheTests {
  [Fact]
  public void MissingCachesAreUnavailableWithoutCreation() {
    using var database = new TemporaryDatabase();
    foreach (string target in new[] { "cache", "instructions" }) {
      string path = target == "cache" ? TranscriptProjectionReader.CachePath(database.Path)
          : InstructionResourceCatalogIndex.GetPath(database.Path);
      Assert.Equal($"The {target} database is unavailable. SQL does not create databases.",
          Error(database, target, HelpQuery("--" + target)));
      Assert.False(File.Exists(path));
    }
  }

  [Fact]
  public void TranscriptCacheReadsStayReadOnlyDuringWritesAndOnlyOwnerRecovers() {
    using var database = new TemporaryDatabase();
    const int version = TranscriptProjectionReader.FormatterVersion;
    string cacheBase = database.Path + ".transcript-cache.sqlite.simple";
    string cachePath = TranscriptProjectionReader.CachePath(database.Path);
    string sql = HelpQuery("--cache");
    using (var cache = new TranscriptCache(cacheBase, version)) {
      var source = new TranscriptCacheSource(Guid.NewGuid(), Guid.NewGuid(), "fixture");
      Assert.True(cache.Publish(cache.Open(source), [new("block", 0, 0, 1, "stamp", [1])]));
    }
    using (JsonDocument result = Query(database, "cache", sql)) {
      Assert.Equal(version, result.RootElement.GetProperty("Version").GetInt32());
      Assert.Equal(1, result.RootElement.GetProperty("Rows")[0][0].GetInt32());
    }
    Assert.Contains("Only read-only queries", Error(database, "cache", "INSERT INTO packs(data,accessed) VALUES(X'00',0)"), StringComparison.Ordinal);
    using (SqliteConnection writer = Open(cachePath))
    using (SqliteTransaction transaction = writer.BeginTransaction()) {
      using var insert = writer.CreateCommand();
      insert.Transaction = transaction;
      insert.CommandText = "INSERT INTO packs(data,accessed) VALUES(X'02',0)";
      insert.ExecuteNonQuery();
      Assert.Equal(1, Count(database, "cache", sql));
      transaction.Commit();
    }
    Assert.Equal(2, Count(database, "cache", sql));
    using (SqliteConnection writer = Open(cachePath)) {
      using var lockDatabase = writer.CreateCommand();
      lockDatabase.CommandText = "BEGIN EXCLUSIVE";
      lockDatabase.ExecuteNonQuery();
      Assert.Contains("locked", Error(database, "cache", sql), StringComparison.OrdinalIgnoreCase);
      lockDatabase.CommandText = "ROLLBACK";
      lockDatabase.ExecuteNonQuery();
    }

    File.WriteAllText(cachePath, "broken cache");
    Assert.StartsWith("Could not open the cache database", Error(database, "cache", sql), StringComparison.Ordinal);
    Assert.Equal("broken cache", File.ReadAllText(cachePath));
    using var owner = TranscriptCache.OpenRecovering(cacheBase, version);
    using JsonDocument rebuilt = Query(database, "cache", sql);
    Assert.Equal(version, rebuilt.RootElement.GetProperty("Version").GetInt32());
    Assert.Equal(0, rebuilt.RootElement.GetProperty("Rows")[0][0].GetInt32());
  }

  [Fact]
  public void InstructionHelpCountReportsVersionAndUsesPathIdentity() {
    using var database = new TemporaryDatabase();
    string indexPath = InstructionResourceCatalogIndex.GetPath(database.Path);
    string directory = Path.Combine(Path.GetTempPath(), "urd-sql-cache");
    string path = Path.Combine(directory, "file.txt");
    using (var index = InstructionResourceCatalogIndex.Open(indexPath, InstructionResourceCatalogIndex.PathNames))
      index.Apply([new(directory, [path])]);

    using JsonDocument result = Query(database, "instructions", HelpQuery("--instructions"));
    Assert.Equal(4, result.RootElement.GetProperty("Version").GetInt32());
    Assert.Equal(1, result.RootElement.GetProperty("Rows")[0][0].GetInt32());
    string literal = path.ToUpperInvariant().Replace("'", "''", StringComparison.Ordinal);
    using JsonDocument identity = Query(database, "instructions", $"SELECT path FROM resource_paths WHERE path COLLATE path_identity = '{literal}'");
    Assert.Equal(InstructionResourceCatalogIndex.PathNames.Equals(path, path.ToUpperInvariant()),
        identity.RootElement.GetProperty("Rows").GetArrayLength() == 1);
  }

  private static string HelpQuery(string option) {
    string prefix = $"urd sql {option} '";
    string line = SqlCommand.Help.Split('\n').Single(line => line.StartsWith(prefix, StringComparison.Ordinal));
    return line[prefix.Length..^1];
  }

  private static JsonDocument Query(TemporaryDatabase database, string target, string sql) =>
      JsonDocument.Parse(SqlQuery.Run(database.Path, target, sql, "", ""));

  private static string Error(TemporaryDatabase database, string target, string sql) {
    using JsonDocument result = Query(database, target, sql);
    return result.RootElement.GetProperty("Error").GetString()!;
  }

  private static int Count(TemporaryDatabase database, string target, string sql) {
    using JsonDocument result = Query(database, target, sql);
    return result.RootElement.GetProperty("Rows")[0][0].GetInt32();
  }

  private static SqliteConnection Open(string path) {
    var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
    connection.Open();
    return connection;
  }
}
