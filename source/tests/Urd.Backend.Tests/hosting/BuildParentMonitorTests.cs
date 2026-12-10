using System.Diagnostics;
using System.Globalization;
using Urd.Backend.Tests.Support;
using Urd.Server;
using Xunit;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Hosting;

public sealed class BuildParentMonitorTests {
  [Fact]
  public async Task ServerReleasesProfileWhenHostDiesWithoutForwardingShutdown() {
    if (OperatingSystem.IsWindows())
      return;
    using var database = new TemporaryDatabase("urd-builds");
    string dataRoot = Path.GetDirectoryName(database.Path)!;
    using var host = Process.Start(new ProcessStartInfo("sleep", "60") { UseShellExecute = false })
        ?? throw new InvalidOperationException("Could not start the test host process.");
    try {
      await using var server = new ServerProcess(["--data-root", dataRoot, "--port", "0"],
          new Dictionary<string, string> {
            [BuildHostProtocol.State] = Path.Combine(dataRoot, "host-state.json"),
            [BuildHostProtocol.BuildId] = "test-build",
            [BuildHostProtocol.Pid] = host.Id.ToString(CultureInfo.InvariantCulture)
          });
      await server.WaitForReadyAsync();
      host.Kill();
      await host.WaitForExitAsync().WaitAsync(TestTimeout);
      Assert.Equal(0, await server.WaitForExitAsync());
      using var profileLease = new FileStream(Path.Combine(dataRoot, "urd.lock"), FileMode.Open, FileAccess.ReadWrite,
          FileShare.None);
      Assert.True(profileLease.CanWrite);
    } finally {
      if (!host.HasExited)
        host.Kill();
      await host.WaitForExitAsync().WaitAsync(TestTimeout);
    }
  }
}
