namespace Urd.Launcher;

// Normal builds share one per-user profile; an isolated launch gets a fresh temporary profile.
internal sealed record LauncherOptions {
  public string DataRoot { get; private init; } = "";
  public bool IsolatedProfile { get; private init; }
  public bool NoOpen { get; private init; }
  public bool NoTray { get; private init; }
  public bool DefaultProfile { get; private init; }
  public bool Staged { get; private init; }

  public static LauncherOptions Parse(string[] args) => Parse(args,
      Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

  internal static LauncherOptions Parse(string[] args, string localApplicationData) =>
      Parse(args, localApplicationData, Path.GetTempPath());

  internal static LauncherOptions Parse(
      string[] args, string localApplicationData, string temporaryDirectory) {
    ArgumentNullException.ThrowIfNull(args);
    string? dataRoot = null;
    bool isolatedProfile = false;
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
        case "--isolated-profile":
          isolatedProfile = true;
          break;
        default:
          throw new ArgumentException($"Unknown option '{option}'.", nameof(args));
      }
      index += option == "--data-root" ? 2 : 1;
    }

    if (isolatedProfile && dataRoot is not null)
      throw new ArgumentException("--isolated-profile cannot be combined with --data-root.", nameof(args));
    bool defaultProfile = !isolatedProfile && dataRoot is null;
    dataRoot ??= isolatedProfile
        ? IsolatedDataRoot(temporaryDirectory)
        : DefaultDataRoot(localApplicationData);
    if (string.IsNullOrWhiteSpace(dataRoot) || !Path.IsPathFullyQualified(dataRoot))
      throw new ArgumentException("Data root must be a nonempty, fully qualified path.", nameof(args));
    return new LauncherOptions {
      DataRoot = Path.GetFullPath(dataRoot), IsolatedProfile = isolatedProfile,
      NoOpen = noOpen, NoTray = noTray, Staged = staged, DefaultProfile = defaultProfile
    };
  }

  private static string IsolatedDataRoot(string temporaryDirectory) {
    if (string.IsNullOrWhiteSpace(temporaryDirectory) || !Path.IsPathFullyQualified(temporaryDirectory))
      throw new InvalidOperationException("A fully qualified temporary directory is required for an isolated profile.");
    return Path.Combine(temporaryDirectory, "urd-isolated-" + Guid.NewGuid().ToString("N"));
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
