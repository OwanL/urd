using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Core.Storage;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class BuildCatalogTests {
  [Fact]
  public void CatalogUsesManifestThenLegacyNameThenLastWriteTime() {
    using var profile = new TemporaryDatabase("urd-builds");
    string root = Path.GetDirectoryName(profile.Path)!;
    string newest = MakeBuild(root, "custom");
    string legacy = MakeBuild(root, "Urd-linux-x64-20250701-142302-abcdef");
    string oldest = MakeBuild(root, "older");
    var instant = new DateTimeOffset(2026, 9, 1, 1, 2, 3, TimeSpan.Zero);
    var manifest = new BuildManifest(1, "custom", "linux-x64", instant, DatabaseSchema.CurrentVersion - 1,
        "a1b2c3d", "main", true);
    File.WriteAllText(Path.Combine(newest, "build-manifest.json"), JsonSerializer.Serialize(manifest, JsonSerializerOptions.Web));
    File.WriteAllText(Path.Combine(legacy, "build-manifest.json"), "malformed");
    Directory.SetLastWriteTimeUtc(oldest, DateTime.UnixEpoch);

    Assert.Collection(BuildCatalog.ListBuilds(root, "older", Path.GetFileName(legacy), "custom"),
        entry => {
          Assert.Equal(instant, entry.BuiltAtUtc);
          Assert.Equal("a1b2c3d", entry.GitCommit);
          Assert.Equal("main", entry.GitBranch);
          Assert.True(entry.GitDirty);
          Assert.True(entry.IsLatest);
          Assert.True(entry.IsHost);
          Assert.False(entry.SchemaCompatible);
        }, entry => {
          Assert.Equal(new DateTimeOffset(2025, 7, 1, 14, 23, 2, TimeSpan.Zero), entry.BuiltAtUtc);
          Assert.Equal("linux-x64", entry.Rid);
          Assert.True(entry.IsPrevious);
          Assert.Null(entry.SchemaVersion);
          Assert.True(entry.SchemaCompatible);
        }, entry => {
          Assert.Equal(DateTimeOffset.UnixEpoch, entry.BuiltAtUtc);
          Assert.True(entry.IsCurrent);
        });
  }

  [Fact]
  public void CatalogRejectsTraversalLinksAndIncompleteBuilds() {
    using var profile = new TemporaryDatabase("urd-builds");
    string root = Path.GetDirectoryName(profile.Path)!;
    string external = MakeBuild(root, "external");
    string builds = Directory.CreateDirectory(Path.Combine(root, "builds")).FullName;
    string valid = MakeBuild(builds, "valid");
    _ = MakeBuild(builds, ".build-temp");
    string incomplete = MakeBuild(builds, "incomplete");
    File.Delete(Path.Combine(incomplete, "app", "wwwroot", "index.html"));
    if (!OperatingSystem.IsWindows()) {
      string nonexecutable = MakeBuild(builds, "nonexecutable");
      File.SetUnixFileMode(Path.Combine(nonexecutable, "app", "Urd.Server"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
      Directory.CreateSymbolicLink(Path.Combine(builds, "link"), external);
      Directory.CreateSymbolicLink(Path.Combine(builds, "incomplete", "app", "wwwroot", "index.html"),
          Path.Combine(external, "app", "wwwroot", "index.html"));
      string appLink = Directory.CreateDirectory(Path.Combine(builds, "app-link")).FullName;
      Directory.CreateSymbolicLink(Path.Combine(appLink, "app"), Path.Combine(external, "app"));
    }

    Assert.Null(BuildCatalog.ResolveBuildDirectory(builds, "../external"));
    Assert.Null(BuildCatalog.ResolveBuildDirectory(builds, "foo\\..\\external"));
    Assert.Null(BuildCatalog.ResolveBuildDirectory(builds, external));
    Assert.Null(BuildCatalog.ResolveBuildDirectory(builds, ".build-temp"));
    Assert.Null(BuildCatalog.ResolveBuildDirectory(builds, "incomplete"));
    Assert.Equal(valid, BuildCatalog.ResolveBuildDirectory(builds, "valid"));
    Assert.Equal("valid", Assert.Single(BuildCatalog.ListBuilds(builds)).BuildId);
  }

  private static string MakeBuild(string root, string id) {
    string directory = Path.Combine(root, id);
    string app = Path.Combine(directory, "app");
    Directory.CreateDirectory(Path.Combine(app, "wwwroot"));
    string server = Path.Combine(app, OperatingSystem.IsWindows() ? "Urd.Server.exe" : "Urd.Server");
    File.WriteAllText(server, "test");
    if (!OperatingSystem.IsWindows())
      File.SetUnixFileMode(server, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    File.WriteAllText(Path.Combine(app, "wwwroot", "index.html"), "test");
    return directory;
  }
}
