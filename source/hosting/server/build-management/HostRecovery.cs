using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Urd.Server;

// Never take a state path from a profile. Only a user-owned binding can name an external file.
internal static class HostRecovery {
  private sealed record Binding(string Id, string StatePath);
  private sealed record LegacyLaunch(string Id, string? Launcher, string[] Arguments);
  private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
  private static readonly StringComparison Paths = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

  internal static bool Check(string root, string? hostState = null, string? home = null) {
    string standard = Path.Combine(root, "host-state.json");
    string state = hostState ?? standard;
    try {
      string marker = Path.Combine(root, ".urd-host-id");
      string legacyMarker = Path.Combine(root, ".urd-launch-id");
      string binding = UserFile(root, "hosts", home);
      string legacy = UserFile(root, "launches", home);
      bool bound = Exists(binding);
      if (bound) {
        var saved = JsonSerializer.Deserialize<Binding>(Read(binding)) ?? throw new IOException();
        state = RequirePath(saved.StatePath, hostState);
        RequireMarker(marker, saved.Id, hostState);
      } else if (Exists(marker)) {
        throw new IOException();
      }

      // A previous standalone launch may be the only record of a custom --state-file.
      // Read only the profile and state paths; never replay or resolve an executable.
      bool previous = Exists(legacy);
      if (previous) {
        var saved = JsonSerializer.Deserialize<LegacyLaunch>(Read(legacy)) ?? throw new IOException();
        if (saved.Arguments is not { Length: > 0 } || saved.Launcher is not null &&
            (!Path.IsPathFullyQualified(saved.Launcher) || saved.Arguments[0] == "--host"))
          throw new IOException();
        if (saved.Launcher is null) {
          string[] args = saved.Arguments;
          if (args[0] != "--host" || !SamePath(root, Option(args, "--data-root") ?? ""))
            throw new IOException();
          state = RequirePath(Option(args, "--state-file") ?? standard, bound ? state : hostState);
          bound = true;
        }
        if (saved.Launcher is null || Exists(legacyMarker))
          RequireMarker(legacyMarker, saved.Id, hostState);
      } else if (Exists(legacyMarker)) {
        throw new IOException();
      }

      if (!SamePath(standard, state))
        CheckState(root, standard, required: false, recovering: false);
      string backups = Path.Combine(root, "host-backups");
      bool required = bound;
      if (Exists(backups)) {
        BuildHostRestore.CheckBackupDirectory(backups);
        required |= Directory.EnumerateFiles(backups, "*.sqlite").Any();
      }
      bool firstRun = CheckState(root, state, required, hostState is not null);
      if (previous) {
        if (bound)
          Bind(root, state, home);
        File.Delete(legacyMarker);
        File.Delete(legacy);
      }
      return firstRun;
    } catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException
        or NotSupportedException or InvalidOperationException) {
      throw new InvalidOperationException("Cannot verify profile recovery. Restore any missing or damaged user binding and host state, " +
          $"then use the original Host with its original --state-file ({state}).", error);
    }
  }

  private static bool CheckState(string root, string path, bool required, bool recovering) {
    if (!Exists(path)) {
      if (required || Exists(path + ".host.lock") || Exists(path + ".lock"))
        throw new IOException();
      return true;
    }
    using var stream = OpenRegularFile(path);
    var state = JsonSerializer.Deserialize<BuildHostState>(stream, Json);
    if (state is null || !BuildCatalog.ValidId(state.CurrentBuildId))
      throw new IOException();
    if (state.ActiveTrial is not { } trial)
      return false;
    if (!recovering || trial.PreviousBuildId != state.CurrentBuildId || !BuildCatalog.ValidId(trial.CandidateBuildId) ||
        trial.CandidateBuildId == trial.PreviousBuildId || trial.Phase is not (BuildHostProtocol.Pending or
            BuildHostProtocol.Starting or BuildHostProtocol.AwaitingConfirmation or BuildHostProtocol.Confirmed or BuildHostProtocol.RollingBack))
      throw new IOException();
    BuildHostRestore.ValidateBackupPaths(root, trial);
    return false;
  }

  // Keep this independent of older children's launch publication and revocation. A managed
  // host using the standard state needs only its durable sibling lock, not a writable home.
  internal static void Bind(string root, string state, string? home = null, bool managed = false) {
    if (managed && SamePath(state, Path.Combine(root, "host-state.json")))
      return;
    string file = UserFile(root, "hosts", home);
    string marker = Path.Combine(root, ".urd-host-id");
    if (Exists(file)) {
      var saved = JsonSerializer.Deserialize<Binding>(Read(file)) ?? throw new IOException();
      if (!SamePath(saved.StatePath, state))
        throw new IOException();
      RequireMarker(marker, saved.Id, state);
      if (!Exists(marker))
        Replace(marker, saved.Id);
      return;
    }
    string id = Guid.NewGuid().ToString("N");
    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
    Replace(file, JsonSerializer.Serialize(new Binding(id, state)));
    Replace(marker, id);
  }

  private static string? Option(string[] args, string name) {
    int index = Array.IndexOf(args, name);
    if (index < 0)
      return null;
    if (index + 1 >= args.Length || Array.LastIndexOf(args, name) != index)
      throw new IOException();
    return args[index + 1];
  }

  private static bool SamePath(string left, string right) => Path.IsPathFullyQualified(right) &&
      Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)).Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)), Paths);

  private static string RequirePath(string path, string? expected) {
    if (!Path.IsPathFullyQualified(path) || expected is not null && !SamePath(path, expected))
      throw new IOException($"Expected --state-file {path}.");
    return path;
  }

  private static void RequireMarker(string marker, string id, string? hostState) {
    if (!Guid.TryParseExact(id, "N", out _))
      throw new IOException();
    // Only the original host with a matching user binding may recreate a lost marker.
    // A different marker could identify a different profile at this path.
    if (hostState is not null && !Exists(marker))
      return;
    string[] parts = Read(marker).Split(':');
    if (parts[0] != id || parts.Length > 2 || parts.Length == 2 &&
        (!marker.EndsWith(".urd-launch-id", StringComparison.Ordinal) || !Guid.TryParseExact(parts[1], "N", out _)))
      throw new IOException();
  }

  internal static string UserFile(string root, string directory, string? home) {
    home ??= OperatingSystem.IsWindows() ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
        : Environment.GetEnvironmentVariable("HOME");
    if (home is null || !Path.IsPathFullyQualified(home))
      throw new IOException("No absolute user directory.");
    string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    string key = OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;
    string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    return Path.Combine(home, OperatingSystem.IsWindows() ? "Urd" : ".local/share/urd", directory, hash + ".json");
  }

  private static bool Exists(string path) {
    try {
      _ = File.GetAttributes(path);
      return true;
    } catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) {
      return false;
    }
  }

  internal static FileStream OpenRegularFile(string path) => OperatingSystem.IsWindows()
      ? WindowsProfileLease.OpenRegularFile(path) : UnixCommandFiles.OpenRegularFile(path);

  private static string Read(string path) {
    if (!OperatingSystem.IsWindows() && !UnixCommandFiles.OwnedPath(path, directory: false))
      throw new IOException();
    using var file = OpenRegularFile(path);
    if (file.Length > 64 * 1024)
      throw new IOException();
    using var reader = new StreamReader(file);
    return reader.ReadToEnd();
  }

  private static void Replace(string path, string text) {
    string temporary = path + "." + Guid.NewGuid().ToString("N");
    try {
      var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
      if (!OperatingSystem.IsWindows())
        options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
      using (var writer = new StreamWriter(new FileStream(temporary, options)))
        writer.Write(text);
      File.Move(temporary, path, overwrite: true);
    } finally {
      File.Delete(temporary);
    }
  }
}
