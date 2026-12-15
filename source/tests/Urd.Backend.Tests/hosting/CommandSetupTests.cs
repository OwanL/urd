using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Urd.Backend.Tests.Support;
using Urd.Core.Tools;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class CommandSetupTests {
  [Fact]
  public async Task ChatCanRunTheCliWithoutALauncherOrShellProfile() {
    if (!OperatingSystem.IsLinux())
      return;
    using var profile = new TemporaryDatabase("urd command");
    string home = Path.GetDirectoryName(profile.Path)!;
    var environment = new Dictionary<string, string> {
      ["HOME"] = home, ["PATH"] = home,
      ["DOTNET_ROOT"] = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "../../.."))
    };
    Assert.Null(CommandSetup.Prepare(environment, intent: null));

    await using var chat = new LinuxChatProcesses("/bin/bash", () => new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Urd.Server")));
    using var output = new MemoryStream();
    await using var call = chat.StartBash("urd --help", home, environment, bytes => output.Write(bytes.Span));
    Assert.Equal(0, await call.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)));
    Assert.Contains("Usage: urd", Encoding.UTF8.GetString(output.ToArray()), StringComparison.Ordinal);
    Assert.False(Directory.Exists(Path.Combine(home, ".local")));
  }

  [Fact]
  public void ExistingCommandLeavesThePathAndRegistrationAlone() {
    using var profile = new TemporaryDatabase("urd command");
    string folder = Path.GetDirectoryName(profile.Path)!;
    string command = Path.Combine(folder, OperatingSystem.IsWindows() ? "urd.exe" : "urd");
    File.WriteAllText(command, "");
    if (!OperatingSystem.IsWindows())
      File.SetUnixFileMode(command, UnixFileMode.UserRead | UnixFileMode.UserExecute);
    var environment = new Dictionary<string, string> { ["PATH"] = folder };
    string intent = OperatingSystem.IsWindows() ? "launcher" : Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
    Assert.Null(CommandSetup.Prepare(environment, intent));
    Assert.Equal(folder, environment["PATH"]);
  }

  [Fact]
  public void SkipLeavesThePathAlone() {
    var environment = new Dictionary<string, string> { ["URD_SKIP_CLI_SETUP"] = "1" };
    Assert.Null(CommandSetup.Prepare(environment, intent: null));
    Assert.False(environment.ContainsKey("PATH"));
  }
}
