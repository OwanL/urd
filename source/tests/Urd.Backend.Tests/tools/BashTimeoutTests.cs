using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

[SupportedOSPlatform("linux")]
public sealed class BashTimeoutTests {
  [Theory]
  [InlineData("sleep 10", "Command timed out.")]
  [InlineData("printf 'partial'; sleep 10", "partial\n\nCommand timed out after 0.5 seconds")]
  [InlineData(":", "(no output)")]
  public async Task TimeoutReportsItsOutcomeAndPreservesOutput(string command, string expected) {
    if (!OperatingSystem.IsLinux())
      return;
    string directory = Directory.CreateTempSubdirectory("urd-bash-timeout-").FullName;
    try {
      await using var processes = new LinuxChatProcesses("/bin/bash", SupervisorStartInfo);
      var tool = new BashTool(processes, new Dictionary<string, string> { ["PATH"] = "/usr/bin:/bin" });
      var context = new ToolContext(directory, Guid.NewGuid(), "timeout-test", false, _ => { });
      ToolOutput result = await tool.RunAsync(JsonSerializer.SerializeToElement(new { command, timeout = 0.5 }),
          context, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
      bool timedOut = command != ":";
      Assert.Equal(timedOut, result.IsError);
      Assert.Equal(timedOut, result.Details!.Value.GetProperty("timedOut").GetBoolean());
      if (command.StartsWith("printf", StringComparison.Ordinal))
        Assert.StartsWith(expected, result.Text, StringComparison.Ordinal);
      else
        Assert.Equal(expected, result.Text);
    } finally {
      Directory.Delete(directory, recursive: true);
    }
  }

  private static ProcessStartInfo SupervisorStartInfo() {
    string appHost = Path.Combine(AppContext.BaseDirectory, "Urd.Server");
    if (File.Exists(appHost))
      return new ProcessStartInfo(appHost);
    var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet");
    info.ArgumentList.Add(typeof(Urd.Server.Program).Assembly.Location);
    return info;
  }
}
