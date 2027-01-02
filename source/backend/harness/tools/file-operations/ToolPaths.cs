namespace Urd.Core.Tools;

// Shared I/O paths and queue identities, including existing parents of new files.
internal static class ToolPaths {
  internal static string TempDirectory => Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));

  public static string Resolve(string path, string workingDirectory) => ResolveLinks(ResolveLexically(path, workingDirectory));

  // Resolve each component of an already normalized absolute path.
  internal static string ResolveLinks(string fullPath) {
    string root = Path.GetPathRoot(fullPath)!;
    string resolved = root;
    foreach (string part in fullPath[root.Length..].Split(
        [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries)) {
      string candidate = Path.Combine(resolved, part);
      FileSystemInfo entry = Directory.Exists(candidate) ? new DirectoryInfo(candidate) : new FileInfo(candidate);
      // A dangling symlink is still an alias: its target may be created by a queued write.
      resolved = entry.Exists || entry.LinkTarget is not null
        ? entry.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? candidate : candidate;
    }
    return resolved;
  }

  internal static bool IsPhysicalDirectory(string path) {
    for (string? directory = path; directory is not null; directory = Path.GetDirectoryName(directory)) {
      if ((File.GetAttributes(directory) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
        return false;
    }
    return true;
  }

  internal static string ResolveLexically(string path, string workingDirectory) {
    ArgumentException.ThrowIfNullOrWhiteSpace(path);
    ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
    return Path.GetFullPath(WindowsDrivePath(path),
      Path.GetFullPath(WindowsDrivePath(workingDirectory)));
  }

  internal static string WindowsDrivePath(string path) {
    if (!OperatingSystem.IsWindows() || path.Length < 2 || path[0] != '/' || !char.IsAsciiLetter(path[1]))
      return path;
    if (path.Length == 2)
      return $"{path[1]}:\\";
    return path[2] == '/' ? $"{path[1]}:\\{path[3..]}" : path;
  }
}
