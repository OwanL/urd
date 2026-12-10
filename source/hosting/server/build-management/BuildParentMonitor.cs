using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace Urd.Server;

internal static class BuildParentMonitor {
  // A forced host exit must not strand a child holding the profile lease during recovery.
  internal static async Task StopWhenHostExitsAsync(CancellationTokenSource stopping) {
    if (Environment.GetEnvironmentVariable(BuildHostProtocol.State) is null
        || Environment.GetEnvironmentVariable(BuildHostProtocol.BuildId) is null
        || !int.TryParse(Environment.GetEnvironmentVariable(BuildHostProtocol.Pid), NumberStyles.None,
            CultureInfo.InvariantCulture, out int pid) || pid <= 1 || pid == Environment.ProcessId)
      return;
    try {
      using var host = Process.GetProcessById(pid);
      await host.WaitForExitAsync(stopping.Token);
    } catch (Exception failure) when (failure is ArgumentException or InvalidOperationException or Win32Exception) {
      // The host can exit before the child starts monitoring the process.
    } catch (OperationCanceledException) when (stopping.IsCancellationRequested) {
      return;
    }
    await stopping.CancelAsync();
  }
}
