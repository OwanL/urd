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
    string path = environment.GetValueOrDefault("PATH", "");
    if (path.Split(Path.PathSeparator).Any(HasCommand))
      return null;

    // Chat shells don't read login files. Give them this build's CLI even when
    // permanent registration is inappropriate, fails or hasn't happened yet.
    string directory = Path.Combine(AppContext.BaseDirectory, "agent-bin");
    if (!directory.Contains(Path.PathSeparator) && HasCommand(directory))
      environment["PATH"] = path.Length == 0 ? directory : $"{path}{Path.PathSeparator}{directory}";

    // Only a normal package launch may change the user's PATH after readiness.
    if (OperatingSystem.IsWindows())
      return intent == "launcher" ? new(WindowsCommandSetup.Install) : null;
    if ((OperatingSystem.IsMacOS() || ProfileDiscovery.Supported) &&
        intent == Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture))
      return new(UnixCommandSetup.Install);
    return null;
  }

  private static bool HasCommand(string directory) => OperatingSystem.IsWindows()
      ? WindowsCommandSetup.HasCommand(directory)
      : UnixCommandFiles.IsExecutable(Path.Combine(directory, "urd"));

  internal static void CheckMaster(string master) {
    for (var parent = Directory.GetParent(master); parent?.Parent is { } owner; parent = owner)
      if (parent.Name.Equals("builds", StringComparison.OrdinalIgnoreCase) && File.Exists(Path.Combine(owner.FullName, "source/Urd.slnx")))
        throw new IOException();
  }
}
