using System.Net;
using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Server;
using Xunit;
using static Urd.Backend.Tests.Support.HttpTest;

namespace Urd.Backend.Tests.Hosting;

public sealed class FileRoutesTests {
  [Fact]
  public async Task DirectoryBrowsingListsRootsFoldersFiltersAndReportsErrors() {
    using var database = new TemporaryDatabase();
    string ownedDirectory = Path.Combine(Path.GetDirectoryName(database.Path)!, "folder-browser");
    string parent = Path.Combine(ownedDirectory, "parent");
    string alpha = Path.Combine(parent, "Alpha");
    Directory.CreateDirectory(Path.Combine(alpha, "nested"));
    Directory.CreateDirectory(Path.Combine(parent, "beta"));
    await using var server = new RunningServer(RunningServer.OptionsFor(database));
    await server.WaitForReadyAsync();

    const string route = "/api/files/directories";
    JsonElement roots = await GetJsonAsync(server.Client, route);
    Assert.Equal(JsonValueKind.Null, roots.GetProperty("parentPath").ValueKind);
    if (OperatingSystem.IsWindows()) {
      Assert.Equal(JsonValueKind.Null, roots.GetProperty("path").ValueKind);
      string systemDrive = Path.GetPathRoot(database.Path)!;
      Assert.Contains(roots.GetProperty("directories").EnumerateArray(), directory =>
          string.Equals(directory.GetProperty("path").GetString(), systemDrive, StringComparison.OrdinalIgnoreCase));
    } else {
      Assert.Equal(Path.GetPathRoot(Environment.CurrentDirectory), roots.GetProperty("path").GetString());
    }

    string parentUrl = $"{route}?path={Uri.EscapeDataString(parent)}";
    JsonElement listing = await GetJsonAsync(server.Client, parentUrl);
    Assert.Equal(Path.GetFullPath(parent), listing.GetProperty("path").GetString());
    Assert.Equal(Path.GetDirectoryName(Path.GetFullPath(parent)), listing.GetProperty("parentPath").GetString());
    Assert.Equal(new[] { "Alpha", "beta" }, listing.GetProperty("directories").EnumerateArray()
        .Select(directory => directory.GetProperty("name").GetString()).ToArray());
    Assert.False(listing.GetProperty("truncated").GetBoolean());

    JsonElement filtered = await GetJsonAsync(server.Client, $"{parentUrl}&filter=ALP");
    Assert.Equal("Alpha", Assert.Single(filtered.GetProperty("directories").EnumerateArray()).GetProperty("name").GetString());

    string normalizedRequest = Path.Combine(parent, ".", "Alpha");
    JsonElement child = await GetJsonAsync(server.Client, $"{route}?path={Uri.EscapeDataString(normalizedRequest)}");
    Assert.Equal(Path.GetFullPath(normalizedRequest), child.GetProperty("path").GetString());
    Assert.Equal(Path.GetFullPath(parent), child.GetProperty("parentPath").GetString());
    Assert.Equal("nested", child.GetProperty("directories")[0].GetProperty("name").GetString());

    await AssertStatusAsync(server.Client, HttpMethod.Get, $"{route}?path=relative", HttpStatusCode.BadRequest);
    string missing = Path.Combine(ownedDirectory, "missing");
    await AssertStatusAsync(server.Client, HttpMethod.Get, $"{route}?path={Uri.EscapeDataString(missing)}", HttpStatusCode.NotFound);
    await AssertStatusAsync(server.Client, HttpMethod.Get, route, HttpStatusCode.BadRequest, JsonBody("{}"));
  }

  [Fact]
  public async Task DirectoryPagesCoverSortedFilteredEntriesAndRejectInvalidCursors() {
    using var database = new TemporaryDatabase();
    string parent = Path.Combine(Path.GetDirectoryName(database.Path)!, "directory-pages");
    Directory.CreateDirectory(parent);
    var names = Enumerable.Range(0, 425).Select(i => $"match-{i:D3}").ToList();
    // Only case-sensitive volumes can exercise the ordinal tie-break across pages.
    Directory.CreateDirectory(Path.Combine(parent, "other"));
    if (!Directory.Exists(Path.Combine(parent, "OTHER"))) {
      names.Add("MATCH-199");
      names.Add("Match-199");
      names.Remove("match-199");
    }
    if (!OperatingSystem.IsWindows())
      names.Add("match-200\\\\page");
    foreach (string name in names)
      Directory.CreateDirectory(Path.Combine(parent, name));

    await using var server = new RunningServer(RunningServer.OptionsFor(database));
    await server.WaitForReadyAsync();
    string url = $"/api/files/directories?path={Uri.EscapeDataString(parent)}&filter=MaTcH";
    var actual = new List<string>();
    string? cursor = null;
    do {
      string pageUrl = cursor is null ? url : $"{url}&after={Uri.EscapeDataString(cursor)}";
      JsonElement page = await GetJsonAsync(server.Client, pageUrl);
      string[] pageNames = page.GetProperty("directories").EnumerateArray()
          .Select(entry => entry.GetProperty("name").GetString()!).ToArray();
      Assert.InRange(pageNames.Length, 1, 200);
      actual.AddRange(pageNames);
      cursor = page.GetProperty("nextCursor").GetString();
      Assert.Equal(cursor is not null, page.GetProperty("truncated").GetBoolean());
      if (cursor is not null)
        Assert.Equal(pageNames[^1], cursor);
    } while (cursor is not null);

    string[] expected = names.Where(name => name.Contains("match", StringComparison.OrdinalIgnoreCase))
        .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
        .ThenBy(name => name, StringComparer.Ordinal).ToArray();
    Assert.Equal(expected, actual);

    foreach (string invalid in new[] { "", ".", "..", $"a{Path.DirectorySeparatorChar}b", "\0" })
      await AssertStatusAsync(server.Client, HttpMethod.Get, $"{url}&after={Uri.EscapeDataString(invalid)}", HttpStatusCode.BadRequest);
    await AssertStatusAsync(server.Client, HttpMethod.Get, $"{url}&after=a&after=b", HttpStatusCode.BadRequest);
  }

  [Fact]
  public void DirectoryListingHonorsCancellationWithCursor() {
    using var cancellation = new CancellationTokenSource();
    cancellation.Cancel();
    Assert.Throws<OperationCanceledException>(() =>
        DirectoryListing.ForPath(Path.GetTempPath(), "filter", "cursor", cancellation.Token));
  }
}
