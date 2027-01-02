using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Urd.Core.Preferences;
using Urd.Core.Tools;

namespace Urd.Core.Context;

internal sealed class FdResourceScanner {
  // Leave room for the executable, flags and OS quoting in a Windows process command line.
  private const int maxBatchPathLength = 24000;
  private readonly string baseDirectory = AppContext.BaseDirectory;
  private static readonly HashSet<string> instructionNames = new(SourceIgnoreRules.InstructionFilenames
      .SelectMany(name => name.Contains('_') ? new[] { name, name.Replace('_', '-') } : [name]), StringComparer.OrdinalIgnoreCase);
  private static readonly string pattern = $"^(?:{string.Join("|", instructionNames.Append("SKILL.md").Select(Regex.Escape))})$";

  // Junk directories below the working directory would otherwise dominate filename scans and
  // watcher pending-event limits: the recycle bin, package stores, build outputs and disposable
  // OS temp artifacts. A scan root at or inside one of these directories is still scanned.
  private static readonly string[] junkDirectories = ["$recycle.bin", "node_modules", "bin", "obj"];
  private static readonly StringComparison nameComparison = OperatingSystem.IsWindows()
      ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
  private static readonly string[] tempDirectories = TempDirectories();

  // TMPDIR can use a linked ancestor (notably /var on macOS). Keep the original exclusion too.
  private static string[] TempDirectories() {
    string temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
    try {
      string resolved = ToolPaths.Resolve(temp, temp);
      return temp.Equals(resolved, nameComparison) ? [temp] : [temp, resolved];
    } catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or NotSupportedException) {
      return [temp];
    }
  }

  internal static bool IsInstructionPath(string path) => instructionNames.Contains(Path.GetFileName(path));
  internal static bool IsSkillPath(string path) => Path.GetFileName(path).Equals("SKILL.md", StringComparison.OrdinalIgnoreCase);
  public static bool IsResourcePath(string path) => IsInstructionPath(path) || IsSkillPath(path);

  // fd prunes unanchored globs against every entry name below the scan root; a glob containing
  // a separator is anchored to the scan root, so a nested copy of the same path stays visible.
  internal static IReadOnlyList<string> ExclusionGlobs(string scanRoot) {
    string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(scanRoot));
    var globs = new List<string>(junkDirectories.Length + tempDirectories.Length);
    globs.AddRange(junkDirectories);
    foreach (string temp in tempDirectories.Where(path => IsBelow(path, root)))
      globs.Add(EscapeGlob(temp[root.Length..].TrimStart(Path.DirectorySeparatorChar).Replace('\\', '/')));
    return globs;
  }

  // True when a scan-root event lies below a directory pruned by ExclusionGlobs.
  internal static bool IsExcluded(string path, string scanRoot) {
    string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(scanRoot));
    foreach (string temp in tempDirectories) {
      if (IsBelow(temp, root) && (path.Equals(temp, nameComparison) || IsBelow(path, temp)))
        return true;
    }
    for (string? ancestor = path; ancestor is not null && !string.Equals(ancestor, root, nameComparison);
        ancestor = Path.GetDirectoryName(ancestor)) {
      if (junkDirectories.Contains(Path.GetFileName(ancestor), StringComparer.OrdinalIgnoreCase))
        return true;
    }
    return false;
  }

  // Match the same scan-root and anchored mount exclusions for a known project path.
  internal static bool IncludesPath(ResourceMountPolicy.Scan scan, string path) =>
      IsBelow(path, scan.Root) && !IsExcluded(path, scan.Root) && !scan.Excludes.Any(exclusion => {
        string excludedPath = Path.Combine(scan.Root, exclusion.Replace('/', Path.DirectorySeparatorChar));
        // The macOS mount plan treats case variants as the same mount, even on a case-sensitive volume.
        var comparison = OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : nameComparison;
        return path.Equals(excludedPath, comparison) || IsBelow(path, excludedPath, comparison);
      });

  private static bool IsBelow(string path, string directory) => IsBelow(path, directory, nameComparison);

  private static bool IsBelow(string path, string directory, StringComparison comparison) => path.Length > directory.Length &&
      path.StartsWith(directory, comparison) &&
      (Path.EndsInDirectorySeparator(directory) || path[directory.Length] == Path.DirectorySeparatorChar);

  private static string EscapeGlob(string path) {
    var result = new StringBuilder(path.Length);
    foreach (char character in path) {
      if (character is '*' or '?' or '[' or ']' or '\\' or '{' or '}' or '!' or '#')
        result.Append('\\');
      result.Append(character);
    }
    return result.ToString();
  }

  // matched receives each absolute path as fd reports it, before the scan completes.
  public async Task<string[]> FindPathsAsync(string directory, CancellationToken cancellation, Action<string>? matched = null) {
    cancellation.ThrowIfCancellationRequested();
    var root = Path.GetFullPath(directory);
    if (!Directory.Exists(root))
      throw new DirectoryNotFoundException(root);
    for (string? path = root; path is not null; path = Path.GetDirectoryName(path)) {
      if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        throw new IOException("The scan directory and its ancestors must not be symbolic links or junctions.");
    }

    var paths = new List<string>();
    foreach (var scan in await PlanAsync(root, cancellation))
      paths.AddRange(await ScanAsync(scan, cancellation, matched));
    return paths.Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToArray();
  }

  internal static async Task<ResourceMountPolicy.Scan[]> PlanAsync(string root, CancellationToken cancellation) {
    if (OperatingSystem.IsLinux())
      return ResourceMountPolicy.Plan(root, await File.ReadAllTextAsync("/proc/self/mountinfo", cancellation));
    if (OperatingSystem.IsMacOS())
      return ResourceMountPolicy.PlanMac(root, ResourceMountPolicy.ReadMacMounts());
    if (OperatingSystem.IsWindows())
      return [new(root, [])];
    throw new PlatformNotSupportedException("Safe mount traversal is not available on this platform.");
  }

  internal async Task<string[]> FindChangedPathsAsync(string[] directories, CancellationToken cancellation) {
    cancellation.ThrowIfCancellationRequested();
    string? linuxMounts = OperatingSystem.IsLinux() ? await File.ReadAllTextAsync("/proc/self/mountinfo", cancellation) : null;
    string? macMounts = OperatingSystem.IsMacOS() ? ResourceMountPolicy.ReadMacMounts() : null;
    var plans = new List<ResourceMountPolicy.Scan>();
    foreach (string directory in directories) {
      cancellation.ThrowIfCancellationRequested();
      if (InstructionResourceCatalogWatch.Entry(directory) != FileAttributes.Directory)
        continue;
      if (linuxMounts is not null)
        plans.AddRange(ResourceMountPolicy.Plan(directory, linuxMounts));
      else if (macMounts is not null)
        plans.AddRange(ResourceMountPolicy.PlanMac(directory, macMounts));
      else if (OperatingSystem.IsWindows())
        plans.Add(new(directory, []));
      else
        throw new PlatformNotSupportedException("Safe mount traversal is not available on this platform.");
    }

    var paths = new List<string>();
    // fd applies the same exclusion globs relative to every search path in one invocation.
    foreach (var group in plans.GroupBy(plan => string.Join('\0', ScanGlobs(plan)))) {
      string[] excludes = group.Key.Split('\0');
      foreach (string[] batch in BatchRoots(group.Select(plan => plan.Root))) {
        try {
          paths.AddRange(await ScanPathsAsync(batch, excludes, cancellation));
        } catch (IOException) when (!batch.Any(Directory.Exists)) {
          // All entries in this batch moved before fd opened them.
        }
      }
    }
    return paths.ToArray();
  }

  private static IEnumerable<string[]> BatchRoots(IEnumerable<string> roots) {
    var batch = new List<string>();
    int length = 0;
    foreach (string root in roots) {
      int next = root.Length + 3;
      if (batch.Count > 0 && length + next > maxBatchPathLength) {
        yield return batch.ToArray();
        batch.Clear();
        length = 0;
      }
      batch.Add(root);
      length += next;
    }
    if (batch.Count > 0)
      yield return batch.ToArray();
  }

  private static IEnumerable<string> ScanGlobs(ResourceMountPolicy.Scan scan) =>
      scan.Excludes.Select(excluded => '/' + EscapeGlob(excluded)).Concat(ExclusionGlobs(scan.Root));

  internal Task<string[]> ScanAsync(ResourceMountPolicy.Scan scan, CancellationToken cancellation, Action<string>? matched = null) =>
      ScanPathsAsync([scan.Root], ScanGlobs(scan), cancellation, matched);

  private async Task<string[]> ScanPathsAsync(string[] roots, IEnumerable<string> excludes, CancellationToken cancellation,
      Action<string>? matched = null) {
    cancellation.ThrowIfCancellationRequested();
    var platform = OperatingSystem.IsWindows() ? "win" : "linux";
    if (OperatingSystem.IsMacOS())
      platform = "osx";
    var architecture = RuntimeInformation.ProcessArchitecture switch {
      Architecture.X64 => "x64",
      Architecture.Arm64 => "arm64",
      _ => throw new PlatformNotSupportedException()
    };
    var executable = Path.Combine(baseDirectory, "fd", $"{platform}-{architecture}", OperatingSystem.IsWindows() ? "fd.exe" : "fd");
    var start = new ProcessStartInfo(executable) {
      UseShellExecute = false,
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      StandardOutputEncoding = Encoding.UTF8,
      StandardErrorEncoding = Encoding.UTF8,
      CreateNoWindow = true
    };
    // Workspaces need not be Git repositories to use .gitignore.
    foreach (var argument in new[] { "--absolute-path", "--hidden", "--no-require-git", "--type", "file", "--print0", "--ignore-case", "--threads", "4" })
      start.ArgumentList.Add(argument);
    if (!OperatingSystem.IsWindows())
      start.ArgumentList.Add("--one-file-system");
    foreach (string exclusion in excludes) {
      start.ArgumentList.Add("--exclude");
      start.ArgumentList.Add(exclusion);
    }
    start.ArgumentList.Add("--");
    start.ArgumentList.Add(pattern);
    foreach (string root in roots)
      start.ArgumentList.Add(root);

    using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the bundled fd scanner.");
    try {
      process.PriorityClass = ProcessPriorityClass.BelowNormal;
    } catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception) {
      // The process may already have exited, or priority adjustment may be unavailable.
    }
    using var registration = cancellation.Register(() => {
      try {
        if (!process.HasExited)
          process.Kill(entireProcessTree: true);
      } catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception) {
        // The process may have already exited.
      }
    });
    var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
    var paths = new List<string>();
    var buffer = new char[4096];
    var pending = new StringBuilder();
    try {
      int count;
      while ((count = await process.StandardOutput.ReadAsync(buffer.AsMemory(), CancellationToken.None)) != 0) {
        for (var i = 0; i < count; i++) {
          if (buffer[i] == '\0') {
            string path = Path.GetFullPath(pending.ToString());
            paths.Add(path);
            pending.Clear();
            matched?.Invoke(path);
          } else {
            pending.Append(buffer[i]);
          }
        }
      }
    } finally {
      await process.WaitForExitAsync(CancellationToken.None);
    }
    var error = await errors;
    cancellation.ThrowIfCancellationRequested();
    if (process.ExitCode != 0)
      throw new IOException($"The bundled fd scanner failed (exit code {process.ExitCode}): {error.Trim()}");
    if (pending.Length != 0)
      throw new IOException("The bundled fd scanner returned an incomplete path.");
    return paths.ToArray();
  }
}
