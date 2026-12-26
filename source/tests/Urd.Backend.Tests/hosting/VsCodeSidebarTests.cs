using System.Net;
using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Server;
using Xunit;
using static Urd.Backend.Tests.Support.HttpTest;

namespace Urd.Backend.Tests.Hosting;

public sealed class VsCodeSidebarTests {
  [Fact]
  public async Task SettingsRequiresALocalDesktopAndBrowserMarker() {
    using var database = new TemporaryDatabase();
    await using var server = new RunningServer(RunningServer.OptionsFor(database));
    await server.WaitForReadyAsync();
    const string url = "/api/hosting/vscode";
    Assert.False((await GetJsonAsync(server.Client, url)).GetProperty("available").GetBoolean());
    await AssertStatusAsync(server.Client, HttpMethod.Post, url, HttpStatusCode.NotFound, JsonBody("{}"));
    await AssertStatusAsync(server.Client, HttpMethod.Post, url, HttpStatusCode.BadRequest, JsonBody("{\"root\":\"/tmp\"}"));
    await AssertStatusAsync(server.Client, HttpMethod.Post, url, HttpStatusCode.Forbidden, JsonBody("{}"), marker: false);
    using var foreign = await RequestAsync(server.Client, HttpMethod.Post, url, JsonBody("{}"), suppliedOrigin: "http://192.168.1.2");
    Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode);
  }

  [Fact]
  public async Task LinuxHandsOffOnlyTheRunningNormalProfileAndDoesNotReplaceOldExtensions() {
    if (!OperatingSystem.IsLinux()) return;
    using var temp = new TemporaryDatabase();
    string root = Path.GetDirectoryName(temp.Path)!;
    string profile = Path.Combine(root, "profile");
    string runtime = Path.Combine(root, "app");
    string extension = Path.Combine(runtime, "vscode", "urd.vsix");
    Directory.CreateDirectory(Path.GetDirectoryName(extension)!);
    await File.WriteAllTextAsync(extension, "test");
    Assert.Null(VsCodeSidebar.ForLinuxCopy(runtime, profile, profile));
    await File.WriteAllTextAsync(Path.Combine(root, "Start.sh"), "test");
    Assert.Null(VsCodeSidebar.ForLinuxCopy(runtime, Path.Combine(root, "other"), profile));
    var sidebar = Assert.IsType<VsCodeSidebar>(VsCodeSidebar.ForLinuxCopy(runtime, profile, profile));
    var origin = new Uri("http://127.0.0.1:34367");
    var calls = new List<string[]>();
    string installed = "urd.urd@0.1.0";
    Task<string> Run(string[] args, CancellationToken _) {
      calls.Add(args);
      return Task.FromResult(installed);
    }
    await Assert.ThrowsAsync<InvalidOperationException>(() => sidebar.OpenAsync(Run, CancellationToken.None, origin));
    Assert.Equal(["--list-extensions", "--show-versions"], Assert.Single(calls));
    string handoff = Path.Combine(root, "vscode", "open.json");
    Assert.False(File.Exists(handoff));
    installed = "other.extension@1.2.3\nurd.urd@0.1.1\n";
    calls.Clear();
    await sidebar.OpenAsync(Run, CancellationToken.None, origin);
    Assert.Equal(2, calls.Count);
    Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(handoff));
    using var json = JsonDocument.Parse(await File.ReadAllBytesAsync(handoff));
    Assert.Equal(root, json.RootElement.GetProperty("root").GetString());
    Assert.Equal("http://127.0.0.1:34367", json.RootElement.GetProperty("origin").GetString());
    string token = json.RootElement.GetProperty("token").GetString()!;
    Assert.Equal(["--open-url", "--", $"vscode://urd.urd/open?{token}"], calls[^1]);
  }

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
    await sidebar.OpenAsync((args, _) => {
      calls.Add(args);
      return Task.FromResult(installed ? "other.extension\r\nURD.urd\r\n" : "urd.urd-tools");
    }, CancellationToken.None);
    Assert.Equal(["--list-extensions"], calls[0]);
    Assert.Equal(installed ? 2 : 3, calls.Count);
    if (!installed) Assert.Equal(["--install-extension", extension], calls[1]);
    using var json = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(local, "Urd", "vscode", "open.json")));
    string token = json.RootElement.GetProperty("token").GetString()!;
    Assert.Matches("^[a-f0-9]{32}$", token);
    Assert.Equal(root, json.RootElement.GetProperty("root").GetString());
    Assert.Equal(["--open-url", "--", $"vscode://urd.urd/open?{token}"], calls[^1]);
  }
}
