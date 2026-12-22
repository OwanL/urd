using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Core.Context;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class SqlCacheTests {
  [Fact]
  public void MissingIndexAndRetiredCacheAreUnavailableWithoutCreation() {
    using var database = new TemporaryDatabase();
    Assert.Equal("The instructions database is unavailable. SQL does not create databases.",
        Error(database, "instructions", HelpQuery("--instructions")));
    Assert.False(File.Exists(InstructionResourceCatalogIndex.GetPath(database.Path)));
    Assert.StartsWith("Unknown SQL database", Error(database, "cache", "SELECT 1"), StringComparison.Ordinal);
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
}
