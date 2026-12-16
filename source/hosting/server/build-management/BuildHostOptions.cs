namespace Urd.Server;

internal sealed record BuildHostOptions(
    string DataRoot, int Port, string BuildsRoot, string? SourceRoot, string StatePath,
    TimeSpan StartupTimeout, TimeSpan TrialTimeout, bool NoTray, string? GitBash) {
  internal bool Standalone { get; init; }
  internal bool StartLatest { get; init; }
  internal TimeSpan ProfileLeaseTimeout { get; init; } = TimeSpan.FromSeconds(5);

  public static BuildHostOptions Parse(string[] args) {
    string? dataRoot = null, buildsRoot = null, sourceRoot = null, statePath = null, gitBash = null;
    int? port = null;
    int startupSeconds = 45, trialSeconds = 180;
    bool noTray = false;
    var seen = new HashSet<string>(StringComparer.Ordinal);
    int i = 1;
    while (i < args.Length) {
      string name = args[i++];
      if (!seen.Add(name))
        throw new ArgumentException($"Duplicate option '{name}'.");
      if (name == "--standalone") {
        if (!StandaloneLaunch.IsInteractive())
          throw new ArgumentException("Standalone control requires a Linux x64 foreground user session.");
        continue;
      }
      if (name == "--no-tray") {
        noTray = true;
        continue;
      }
      if (i >= args.Length || args[i].StartsWith("--", StringComparison.Ordinal))
        throw new ArgumentException($"Missing value for {name}.");
      string value = args[i++];
      switch (name) {
        case "--data-root": dataRoot = AbsolutePath(value, name); break;
        case "--builds-root": buildsRoot = AbsolutePath(value, name); break;
        case "--source-root": sourceRoot = AbsolutePath(value, name); break;
        case "--state-file": statePath = AbsolutePath(value, name); break;
        case "--git-bash": gitBash = AbsolutePath(value, name); break;
        case "--port":
          if (!int.TryParse(value, out int parsedPort) || parsedPort is < 0 or > 65535)
            throw new ArgumentException("Port must be between 0 and 65535.");
          port = parsedPort;
          break;
        case "--startup-timeout-seconds": startupSeconds = PositiveSeconds(value, name); break;
        case "--trial-timeout-seconds": trialSeconds = PositiveSeconds(value, name); break;
        default: throw new ArgumentException($"Unknown option '{name}'.");
      }
    }
    if (dataRoot is null || buildsRoot is null || port is null)
      throw new ArgumentException("--data-root, --port and --builds-root are required.");
    return new(dataRoot, port.Value, buildsRoot, sourceRoot, statePath ?? Path.Combine(dataRoot, "host-state.json"),
        TimeSpan.FromSeconds(startupSeconds), TimeSpan.FromSeconds(trialSeconds), noTray, gitBash) { Standalone = seen.Contains("--standalone") };
  }

  private static string AbsolutePath(string value, string option) {
    if (string.IsNullOrWhiteSpace(value) || !Path.IsPathFullyQualified(value))
      throw new ArgumentException($"{option} requires an absolute path.");
    return Path.GetFullPath(value);
  }

  private static int PositiveSeconds(string value, string option) {
    if (!int.TryParse(value, out int seconds) || seconds <= 0)
      throw new ArgumentException($"{option} requires a positive integer.");
    return seconds;
  }
}
