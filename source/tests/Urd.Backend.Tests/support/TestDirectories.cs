using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Support;

internal static class TestDirectories {
  // The scanner deliberately rejects links, including macOS's /var ancestor of TMPDIR.
  internal static string Temp { get; } = ToolPaths.Resolve(Path.GetTempPath(), Environment.CurrentDirectory);

  internal static void CreateLink(string link, string target) {
    try {
      Directory.CreateSymbolicLink(link, target);
    } catch (Exception exception) when (OperatingSystem.IsWindows() && exception is IOException or UnauthorizedAccessException) {
      using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe") {
        UseShellExecute = false,
        CreateNoWindow = true,
        ArgumentList = { "/c", "mklink", "/J", link, target },
      })!;
      process.WaitForExit();
      Assert.Equal(0, process.ExitCode);
    }
  }
}
