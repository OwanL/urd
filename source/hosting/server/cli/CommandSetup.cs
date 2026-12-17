namespace Urd.Server;

internal sealed class CommandSetup(Action install) {
  internal void Install() => install();

  internal static int Run(string[] args) {
    if (OperatingSystem.IsWindows())
      return WindowsCommandSetup.Run(args);
    if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux() && ProfileDiscovery.Supported)
      return UnixCommandSetup.Run(args);
    Console.Error.WriteLine(CommandLine.Usage);
    return 2;
  }

  internal static CommandSetup? Prepare(Dictionary<string, string> environment, string? intent) {
    if (environment.GetValueOrDefault("URD_SKIP_CLI_SETUP") == "1")
      return null;

    // Relative and empty entries resolve in each chat's working directory, not the server's.
    var entries = environment.GetValueOrDefault("PATH")?.Split(Path.PathSeparator).ToList() ?? [];
    int index = entries.FindIndex(entry => Path.IsPathFullyQualified(DirectoryName(entry)) && HasCommand(entry));
    string? existing = index < 0 ? null : DirectoryName(entries[index]);
    if (existing is not null && !IsUrdDirectory(existing, environment.GetValueOrDefault("HOME")))
      return null;

    // Chat shells don't read login files. Give them this build's CLI even when
    // permanent registration is inappropriate, fails or hasn't happened yet.
    string directory = Path.Combine(AppContext.BaseDirectory, "agent-bin");
    if (existing != directory && !directory.Contains(Path.PathSeparator) && HasCommand(directory)) {
      entries.Insert(index < 0 ? entries.Count : index, directory);
      environment["PATH"] = string.Join(Path.PathSeparator, entries);
    }

    // A ready default launch may retarget an owned command even when already on PATH.
    if (OperatingSystem.IsWindows())
      return intent is "launcher" or "host" ? new(WindowsCommandSetup.Install) : null;
    if ((OperatingSystem.IsMacOS() || ProfileDiscovery.Supported) &&
        (intent == "host" || intent == Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)))
      return new(UnixCommandSetup.Install);
    return null;
  }

  private static string DirectoryName(string entry) => OperatingSystem.IsWindows() ? entry.Trim().Trim('"') : entry;

  private static bool IsUrdDirectory(string directory, string? home) {
    if (IsAgentDirectory(directory))
      return true;
    return OperatingSystem.IsWindows() ? WindowsCommandSetup.IsRegistered(directory)
        : UnixCommandSetup.IsRegistered(directory, home);
  }

  internal static bool IsAgentDirectory(string directory) =>
      Path.GetFileName(Path.TrimEndingDirectorySeparator(directory)) == "agent-bin" &&
      File.Exists(Path.Combine(directory, "..", OperatingSystem.IsWindows() ? "Urd.Server.exe" : "Urd.Server"));

  private static bool HasCommand(string directory) => OperatingSystem.IsWindows()
      ? WindowsCommandSetup.HasCommand(directory)
      : UnixCommandFiles.IsExecutable(Path.Combine(directory, "urd"));
}
