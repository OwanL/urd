namespace Urd.Server;

internal static class StartCommand {
  internal static async Task<int> RunAsync(string[] args, string? root, TextWriter error, TextReader? terminal) {
    string[] stateFile = [];
    if (args is [.. var command, "--state-file", var file] && Path.IsPathFullyQualified(file)) {
      args = command;
      stateFile = ["--state-file", file];
    }
    if (args is not (["start"] or ["start", "--unmanaged"]) || root is null || !Path.IsPathFullyQualified(root)) {
      await error.WriteLineAsync(CommandLine.Usage);
      return 2;
    }
    if (StandaloneLaunch.HasManagerEnvironment(Environment.GetEnvironmentVariables().Keys.Cast<string>())) {
      await error.WriteLineAsync("Cannot start a foreground host from a managed process. Use the existing supervisor.");
      return 1;
    }
    try {
      string master = MasterRoot();
      if (args.Length == 1 && !await ConfirmUnmanagedAsync(root, terminal, error))
        return 1;
      var options = BuildHostOptions.Parse(["--host", "--data-root", root, "--port", "8765", "--no-tray",
          "--builds-root", Path.Combine(master, "builds"), "--source-root", master, .. stateFile]) with {
        StartLatest = true, Standalone = StandaloneLaunch.IsInteractive(fromCommand: true)
      };
      return await BuildHost.RunForegroundAsync(options);
    } catch (Exception failure) {
      await error.WriteLineAsync($"Could not start Urd: {failure.Message}");
      return 1;
    }
  }

  private static async Task<bool> ConfirmUnmanagedAsync(string root, TextReader? terminal, TextWriter error) {
    if (terminal is null) {
      await error.WriteLineAsync("Start requires a terminal or --unmanaged. Never use --unmanaged for a service profile.");
      return false;
    }
    await error.WriteAsync($"Is {root} an unmanaged profile (no service starts it)? [y/N] ");
    string? answer = await terminal.ReadLineAsync();
    return answer?.Trim().ToLowerInvariant() is "y" or "yes";
  }

  // A registered CLI can itself be in builds/<id>/app. Never search the caller's working directory.
  private static string MasterRoot() {
    var app = new DirectoryInfo(AppContext.BaseDirectory);
    if (app.Name != "app" || app.Parent is not { } copy)
      throw new InvalidOperationException("Run the command from a portable Urd installation.");
    if (copy.Parent is { Name: "builds", Parent: { } master } && File.Exists(Path.Combine(master.FullName, "source/Urd.slnx")))
      return master.FullName;
    return copy.FullName;
  }
}
