using System.Diagnostics;
using System.Text.Json;

namespace Urd.Server;

internal static class ProfileCommand {
  internal static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, Action<Uri>? open = null) {
    bool sql = args is ["sql", ..];
    string? root = (sql ? Environment.GetEnvironmentVariable("URD_SQL_ROOT") : null) ??
        DefaultRoot(Environment.GetEnvironmentVariable("HOME"), Environment.GetEnvironmentVariable("XDG_DATA_HOME"));
    if (args is [.. var command, "--data-root", var path]) {
      args = command;
      root = path;
    }
    if (args is ["start", ..])
      return await StartCommand.RunAsync(args, root, error, Console.IsInputRedirected ? null : Console.In);
    if (sql)
      return await SqlCommand.RunAsync(args[1..], root, output, error, Console.IsInputRedirected ? Console.In : null);
    bool write = args is ["settings", "set", _, _];
    bool lifecycle = args is ["keep" or "rollback"] || HostRoute.Valid(args);
    if ((!write && !lifecycle && args is not ["open" or "status" or "builds" or "logs" or "doctor" or "settings"]) ||
        root is null || !Path.IsPathFullyQualified(root)) {
      await error.WriteLineAsync(CommandLine.Usage);
      return 2;
    }
    if (!ProfileDiscovery.Supported) {
      await error.WriteLineAsync("Profile commands require Linux x64.");
      return 1;
    }
    if (lifecycle)
      return await HostRoute.RunAsync(root, args, output, error);
    if (await ProfileDiscovery.QueryAsync(root, args) is not { } response) {
      await error.WriteLineAsync(write ? "Could not confirm the update. Read settings before retrying."
          : "Could not verify a response from the running profile.");
      return 1;
    }
    if (write && response.Result != "{\"Saved\":true}") {
      await error.WriteLineAsync("Invalid setting or value. " + CommandLine.Usage);
      return 2;
    }
    if (args[0] == "open") {
      try {
        (open ?? OpenBrowser)(response.Origin);
      } catch (Exception failure) when (failure is InvalidOperationException or System.ComponentModel.Win32Exception
          or IOException or NotSupportedException) {
        await error.WriteLineAsync("Could not open the browser.");
        return 1;
      }
    }
    string origin = response.Origin.GetLeftPart(UriPartial.Authority);
    if (args[0] == "doctor")
      await output.WriteLineAsync(origin);
    await output.WriteLineAsync(response.Result ?? origin);
    return 0;
  }

  private static void OpenBrowser(Uri origin) =>
      Process.Start(new ProcessStartInfo(origin.AbsoluteUri) { UseShellExecute = true })?.Dispose();

  internal static string? DefaultRoot(string? home, string? dataHome) {
    if (OperatingSystem.IsWindows()) {
      string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
      return Path.IsPathFullyQualified(local) ? Path.Combine(local, "Urd", "profile") : null;
    }
    if (OperatingSystem.IsLinux() && dataHome is not null && Path.IsPathFullyQualified(dataHome))
      return Path.Combine(dataHome, "urd", "profile");
    if (home is null || !Path.IsPathFullyQualified(home))
      return null;
    return Path.Combine(home, OperatingSystem.IsMacOS() ? "Library/Application Support/Urd/profile" : ".local/share/urd/profile");
  }

  // BuildJob and LastOutcome include raw logs. Send only actionable build identities and compatibility.
  internal static byte[] BuildSummary(BuildsStatus status) => JsonSerializer.SerializeToUtf8Bytes(new {
    status.Supervised,
    status.CurrentBuildId,
    status.CurrentSchemaVersion,
    Trial = status.Trial?.CandidateBuildId,
    AttemptId = status.Trial?.AttemptId,
    Builds = status.Builds.Take(100).Select(entry => new {
      entry.BuildId, entry.IsCurrent, entry.IsPrevious, entry.SchemaCompatible
    }),
    Omitted = Math.Max(0, status.Builds.Count - 100)
  });
}
