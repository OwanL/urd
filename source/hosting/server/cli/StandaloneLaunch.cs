using System.Diagnostics;
using System.Text.Json;

namespace Urd.Server;

internal static class StandaloneLaunch {
  internal static bool Allowed() => Environment.UserInteractive && !Managed(Environment.GetEnvironmentVariables().Keys.Cast<string>());

  internal static bool Managed(IEnumerable<string> environment) => environment.Any(key =>
      key.StartsWith("URD_HOST_", StringComparison.Ordinal) || key.StartsWith("SUPERVISOR_", StringComparison.Ordinal) ||
      key is "INVOCATION_ID" or "NOTIFY_SOCKET" or "SYSTEMD_EXEC_PID" or "WATCHDOG_PID" or "LISTEN_PID" or
          "CREDENTIALS_DIRECTORY" or SystemdProfileCredential.EnrollmentVariable);

  internal static bool DefaultProfile(string root) => Environment.GetEnvironmentVariable("URD_BUILD_OUTPUT_ROOT") is null &&
      ProfileCommand.DefaultRoot(Environment.GetEnvironmentVariable("HOME"), Environment.GetEnvironmentVariable("XDG_DATA_HOME")) is { } profile &&
      ProfileChannel.SameDirectory(root, profile);

  internal static void RejectResume() {
    if (Environment.GetEnvironmentVariable("URD_EXPECTED_LAUNCH") is not null ||
        Environment.GetEnvironmentVariable("URD_LAUNCH_ID") is not null)
      throw new InvalidOperationException("Use Start or the original Host with its --state-file, not a saved launch.");
  }

  internal static bool Begin(ServerOptions options, string? state) {
    RejectResume();
    bool standalone = state is not null && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("URD_HOST_LAUNCH")) &&
        Guid.TryParseExact(Environment.GetEnvironmentVariable("URD_HOST_GENERATION"), "N", out _);
    HostRecovery.Check(options.DataRoot, state);
    if (state is not null) {
      // An older supervisor may not yet have recorded its state path.
      HostRecovery.Bind(options.DataRoot, state, managed: !standalone);
      Environment.SetEnvironmentVariable("URD_HOST_LAUNCH", null);
      Environment.SetEnvironmentVariable("URD_HOST_GENERATION", null);
    }
    return standalone || options.Portable && Allowed();
  }

  internal static void PrepareChild(ProcessStartInfo child, BuildHostOptions options) {
    // Older children require these two hints for key restrictions and ready-time PATH setup.
    // Supply the state location only, never a runnable host command or control socket.
    if (options.Standalone) {
      child.Environment["URD_HOST_GENERATION"] = Guid.NewGuid().ToString("N");
      child.Environment["URD_HOST_LAUNCH"] = JsonSerializer.Serialize(new {
        Arguments = new[] { "--host", "--data-root", options.DataRoot, "--state-file", options.StatePath }
      });
    } else {
      child.Environment.Remove("URD_HOST_GENERATION");
      child.Environment.Remove("URD_HOST_LAUNCH");
    }
    if (!options.Standalone || !child.Environment.TryGetValue("URD_PORTABLE_START", out var intent) ||
        intent != "host" || !DefaultProfile(options.DataRoot))
      child.Environment.Remove("URD_PORTABLE_START");
  }
}
