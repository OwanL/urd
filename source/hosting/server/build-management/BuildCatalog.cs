using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Urd.Core.Storage;

namespace Urd.Server;

internal static partial class BuildCatalog {
  private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

  internal static string? ResolveBuildDirectory(string buildsRoot, string buildId) {
    if (string.IsNullOrWhiteSpace(buildId) || buildId.StartsWith('.') || buildId.EndsWith('.') || buildId != buildId.Trim()
        || buildId.Contains("..", StringComparison.Ordinal) || buildId.IndexOfAny(['/', '\\', ':']) != -1
        || buildId.IndexOfAny(Path.GetInvalidFileNameChars()) != -1 || buildId.Any(char.IsControl))
      return null;
    string root = Path.GetFullPath(buildsRoot);
    string directory = Path.GetFullPath(Path.Combine(root, buildId));
    if (!string.Equals(Path.GetRelativePath(root, directory), buildId, StringComparison.Ordinal))
      return null;
    string app = Path.Combine(directory, "app");
    string wwwroot = Path.Combine(app, "wwwroot");
    return IsPlain(directory, directory: true) && IsPlain(app, directory: true) && IsPlain(wwwroot, directory: true)
        && IsPlain(Path.Combine(wwwroot, "index.html"), directory: false) && ResolveServerExecutable(directory) is not null
        ? directory : null;
  }

  internal static string? ResolveServerExecutable(string buildDirectory) {
    string app = Path.Combine(buildDirectory, "app");
    string native = Path.Combine(app, OperatingSystem.IsWindows() ? "Urd.Server.exe" : "Urd.Server");
    if (!IsPlain(native, directory: false))
      return null;
    if (OperatingSystem.IsWindows())
      return native;
    try {
      const UnixFileMode executable = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
      return (File.GetUnixFileMode(native) & executable) != 0 ? native : null;
    } catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) {
      return null;
    }
  }

  internal static IReadOnlyList<BuildEntry> ListBuilds(string buildsRoot, string? currentBuildId = null,
      string? previousBuildId = null, string? hostBuildId = null) {
    if (!Directory.Exists(buildsRoot))
      return [];
    BuildEntry[] entries = Directory.EnumerateDirectories(buildsRoot)
        .Select(Path.GetFileName)
        .OfType<string>()
        .Select(id => ReadEntry(buildsRoot, id, currentBuildId, previousBuildId, hostBuildId))
        .OfType<BuildEntry>()
        .OrderByDescending(entry => entry.BuiltAtUtc)
        .ThenByDescending(entry => entry.BuildId, StringComparer.Ordinal)
        .ToArray();
    if (entries.Length != 0)
      entries[0] = entries[0] with { IsLatest = true };
    return entries;
  }

  internal static string LatestRunnable(string buildsRoot) {
    string runtime = System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier;
    foreach (BuildEntry entry in ListBuilds(buildsRoot)) {
      if (!entry.SchemaCompatible || entry.Rid != runtime)
        continue;
      if (OperatingSystem.IsWindows() || UnixCommandFiles.IsExecutable(Path.Combine(buildsRoot, entry.BuildId, "app", "Urd.Server")))
        return entry.BuildId;
    }
    throw new InvalidOperationException($"No compatible {runtime} build found in {buildsRoot}.");
  }

  private static BuildEntry? ReadEntry(string buildsRoot, string id, string? current, string? previous, string? host) {
    if (ResolveBuildDirectory(buildsRoot, id) is not { } directory)
      return null;
    BuildManifest? manifest = ReadManifest(directory, id);
    Match legacy = LegacyName().Match(id);
    DateTimeOffset builtAt = manifest?.BuiltAtUtc.ToUniversalTime() ?? LegacyBuildTime(legacy, directory);
    int? schema = manifest?.SchemaVersion;
    return new(id, builtAt, manifest?.Rid ?? (legacy.Success ? legacy.Groups[1].Value : null), schema,
        manifest?.GitCommit, manifest?.GitBranch, manifest?.GitDirty, id == current, id == previous, false, id == host,
        schema is null or >= DatabaseSchema.CurrentVersion);
  }

  private static BuildManifest? ReadManifest(string directory, string id) {
    string path = Path.Combine(directory, "build-manifest.json");
    if (!IsPlain(path, directory: false))
      return null;
    try {
      using var stream = File.OpenRead(path);
      if (stream.Length > 64 * 1024)
        return null;
      var manifest = JsonSerializer.Deserialize<BuildManifest>(stream, Json);
      return manifest is { Version: 1 } && manifest.BuildId == id && manifest.BuiltAtUtc != default ? manifest : null;
    } catch (Exception failure) when (failure is JsonException or IOException or UnauthorizedAccessException) {
      return null;
    }
  }

  private static DateTimeOffset LegacyBuildTime(Match legacy, string directory) => legacy.Success &&
      DateTimeOffset.TryParseExact(legacy.Groups[2].Value, "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture,
          DateTimeStyles.AssumeUniversal, out var builtAt) ? builtAt : Directory.GetLastWriteTimeUtc(directory);

  private static bool IsPlain(string path, bool directory) {
    try {
      FileAttributes attributes = File.GetAttributes(path);
      return (attributes & FileAttributes.ReparsePoint) == 0 && ((attributes & FileAttributes.Directory) != 0) == directory;
    } catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) {
      return false;
    }
  }

  [GeneratedRegex(@"^Urd-(.+?)-(\d{8}-\d{6})-.+$", RegexOptions.CultureInvariant)]
  private static partial Regex LegacyName();
}
