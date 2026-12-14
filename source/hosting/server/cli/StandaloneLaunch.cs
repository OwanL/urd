using System.Runtime.InteropServices;

namespace Urd.Server;

internal static class StandaloneLaunch {
  // Only an explicitly selected foreground terminal launch. Never infer ownership from a free lock.
  internal static bool IsInteractive() {
    if (!ProfileDiscovery.Supported || !HasLaunchOwner())
      return false;
    try {
      return IsUserSession(File.ReadAllLines("/proc/self/cgroup"), Environment.GetEnvironmentVariables().Keys.Cast<string>());
    } catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) {
      return false;
    }
  }

  // Limit enrollment to Host.sh exec'd as a foreground job directly by an interactive
  // Bash session leader. A wrapper, command script or supervisor in that session is not the owner.
  internal static bool HasLaunchOwner() {
    int parent = getppid();
    if (parent <= 1 || getsid(0) != parent || ForegroundProcessGroup(0) != Environment.ProcessId)
      return false;
    try {
      string? launcher = new FileInfo("/proc/self/fd/9").LinkTarget;
      if (launcher is null || !Path.IsPathFullyQualified(launcher) || Path.GetFileName(launcher) != "Host.sh" || !File.Exists(launcher))
        return false;
      string proc = $"/proc/{parent}";
      if (new FileInfo(Path.Combine(proc, "exe")).LinkTarget is not ("/usr/bin/bash" or "/bin/bash"))
        return false;
      string[] arguments = File.ReadAllText(Path.Combine(proc, "cmdline")).Split('\0', StringSplitOptions.RemoveEmptyEntries);
      return arguments is [var shell] && Path.GetFileName(shell) is "bash" or "-bash" && getppid() == parent;
    } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
      return false;
    }
  }

  [DllImport("libc")]
  private static extern int getppid();

  [DllImport("libc")]
  private static extern int getsid(int pid);

  internal static bool IsUserSession(string[] membership, IEnumerable<string> environment) {
    if (membership is not [var group] || group.Split('/') is not ["0::", "user.slice", var user, var scope] ||
        !user.StartsWith("user-", StringComparison.Ordinal) || !user.EndsWith(".slice", StringComparison.Ordinal) ||
        !scope.StartsWith("session-", StringComparison.Ordinal) || !scope.EndsWith(".scope", StringComparison.Ordinal))
      return false;
    return !environment.Any(key => key.StartsWith("URD_HOST_", StringComparison.Ordinal) ||
        key.StartsWith("SUPERVISOR_", StringComparison.Ordinal) || key is "INVOCATION_ID" or "NOTIFY_SOCKET" or
        "SYSTEMD_EXEC_PID" or "WATCHDOG_PID" or "LISTEN_PID" or "URD_SYSTEMD_PROFILE_KEY");
  }

  [DllImport("libc", EntryPoint = "tcgetpgrp")]
  private static extern int ForegroundProcessGroup(int descriptor);
}
