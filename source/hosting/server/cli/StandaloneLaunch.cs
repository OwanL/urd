namespace Urd.Server;

// Only explicit portable and --standalone entry points can enroll a launch. Ordinary
// servers and manager-owned hosts never become controllable by acquiring a lease.
internal static class StandaloneLaunch {
  internal static bool Allowed() => Environment.UserInteractive && !Managed(Environment.GetEnvironmentVariables().Keys.Cast<string>());

  internal static bool Managed(IEnumerable<string> environment) => environment.Any(key =>
      key.StartsWith("URD_HOST_", StringComparison.Ordinal) || key.StartsWith("SUPERVISOR_", StringComparison.Ordinal) ||
      key is "INVOCATION_ID" or "NOTIFY_SOCKET" or "SYSTEMD_EXEC_PID" or "WATCHDOG_PID" or "LISTEN_PID" or
          "CREDENTIALS_DIRECTORY" or SystemdProfileCredential.EnrollmentVariable);
}
