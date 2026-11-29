using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class VsCodeSidebarTests {
  [Theory]
  [InlineData(false, false)]
  [InlineData(true, true)]
  public async Task OpenUsesCurrentRuntimeAndInstallsOnlyWhenMissing(bool staged, bool installed) {
    using var temp = new TemporaryDatabase();
    string root = Path.GetDirectoryName(temp.Path)!;
    string data = Path.Combine(root, "data");
    string runtime = staged ? Path.Combine(root, "custom", "app") : Path.Combine(root, "app");
    Directory.CreateDirectory(Path.Combine(runtime, "vscode"));
    string extension = Path.Combine(runtime, "vscode", "urd.vsix");
    await File.WriteAllTextAsync(extension, "test");
    Assert.Null(VsCodeSidebar.ForCopy(data, runtime));
    await File.WriteAllTextAsync(Path.Combine(root, "Start.exe"), "test");
    Assert.Null(VsCodeSidebar.ForCopy(data, Path.Combine(root, "staged", "app")));
    VsCodeSidebar sidebar = Assert.IsType<VsCodeSidebar>(VsCodeSidebar.ForCopy(data, runtime));
    var calls = new List<string[]>();
    await sidebar.OpenAsync(root, (args, _) => {
      calls.Add(args);
      return Task.FromResult(installed ? "other.extension\r\nURD.urd\r\n" : "urd.urd-tools");
    }, CancellationToken.None);
    Assert.Equal(["--list-extensions"], calls[0]);
    Assert.Equal(installed ? 2 : 3, calls.Count);
    if (!installed) Assert.Equal(["--install-extension", extension], calls[1]);
    using var json = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(root, "Urd", "vscode", "open.json")));
    string token = json.RootElement.GetProperty("token").GetString()!;
    Assert.Matches("^[a-f0-9]{32}$", token);
    Assert.Equal(root, json.RootElement.GetProperty("root").GetString());
    Assert.Equal(["--open-url", "--", $"vscode://urd.urd/open?{token}"], calls[^1]);
  }
}
