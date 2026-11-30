namespace Urd.Launcher;

// Resolves the one normal per-user profile; isolated callers must supply their own data root.
internal sealed record LauncherOptions {
  public string DataRoot { get; private init; } = "";
  public bool NoOpen { get; private init; }
  public bool NoTray { get; private init; }
  public bool Staged { get; private init; }

  public static LauncherOptions Parse(string[] args) => Parse(args,
      Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

  internal static LauncherOptions Parse(string[] args, string localApplicationData) {
    ArgumentNullException.ThrowIfNull(args);
    string? dataRoot = null;
    bool noOpen = false;
    bool noTray = false;
    bool staged = false;
    var seen = new HashSet<string>(StringComparer.Ordinal);

    int index = 0;
    while (index < args.Length) {
      string option = args[index];
      if (!seen.Add(option))
        throw new ArgumentException($"Duplicate {option} option.", nameof(args));
      switch (option) {
        case "--no-open":
          noOpen = true;
          break;
        case "--no-tray":
          noTray = true;
          break;
        case "--staged":
          staged = true;
          break;
        case "--data-root":
          dataRoot = ReadValue(args, index);
          break;
        default:
          throw new ArgumentException($"Unknown option '{option}'.", nameof(args));
      }
      index += option == "--data-root" ? 2 : 1;
    }

    dataRoot ??= DefaultDataRoot(localApplicationData);
    if (string.IsNullOrWhiteSpace(dataRoot) || !Path.IsPathFullyQualified(dataRoot))
      throw new ArgumentException("Data root must be a nonempty, fully qualified path.", nameof(args));
    return new LauncherOptions {
      DataRoot = Path.GetFullPath(dataRoot), NoOpen = noOpen, NoTray = noTray, Staged = staged
    };
  }

  private static string DefaultDataRoot(string localApplicationData) {
    if (string.IsNullOrWhiteSpace(localApplicationData) || !Path.IsPathFullyQualified(localApplicationData))
      throw new InvalidOperationException("LOCALAPPDATA is unavailable.");
    return Path.Combine(localApplicationData, "Urd", "profile");
  }

  private static string ReadValue(string[] args, int index) {
    string? value = index + 1 < args.Length ? args[index + 1] : null;
    if (value is null || value.StartsWith("--", StringComparison.Ordinal))
      throw new ArgumentException($"Missing value for {args[index]}.", nameof(args));
    return value;
  }
}
