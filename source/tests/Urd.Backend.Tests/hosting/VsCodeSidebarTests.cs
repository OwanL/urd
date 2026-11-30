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
    string parent = Path.GetDirectoryName(temp.Path)!;
    string root = staged ? parent : Path.Combine(parent, "custom");
    string local = Path.Combine(parent, "local");
    string profile = Path.Combine(local, "Urd", "profile");
    string runtime = staged ? Path.Combine(root, "custom", "app") : Path.Combine(root, "app");
    Directory.CreateDirectory(Path.Combine(runtime, "vscode"));
    string extension = Path.Combine(runtime, "vscode", "urd.vsix");
    await File.WriteAllTextAsync(extension, "test");
    Assert.Null(VsCodeSidebar.ForCopy(runtime, profile, local));
    await File.WriteAllTextAsync(Path.Combine(root, "Start.exe"), "test");
    Assert.Null(VsCodeSidebar.ForCopy(Path.Combine(root, "staged", "app"), profile, local));
    VsCodeSidebar sidebar = Assert.IsType<VsCodeSidebar>(VsCodeSidebar.ForCopy(runtime, profile, local));
    Assert.Null(VsCodeSidebar.ForCopy(runtime, Path.Combine(parent, "isolated"), local));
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
