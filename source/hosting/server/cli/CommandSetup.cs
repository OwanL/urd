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
    if (intent is null || environment.GetValueOrDefault("URD_SKIP_CLI_SETUP") == "1")
      return null;
    if (OperatingSystem.IsWindows())
      return intent == "launcher" ? WindowsCommandSetup.Prepare(environment) : null;
    if ((OperatingSystem.IsMacOS() || OperatingSystem.IsLinux() && ProfileDiscovery.Supported) &&
        UnixCommandSetup.Prepare(environment, intent) is { } setup)
      return new(setup.Install);
    return null;
  }

  internal static void CheckMaster(string master) {
    for (var parent = Directory.GetParent(master); parent?.Parent is { } owner; parent = owner)
      if (parent.Name.Equals("builds", StringComparison.OrdinalIgnoreCase) && File.Exists(Path.Combine(owner.FullName, "source/Urd.slnx")))
        throw new IOException();
  }
}
