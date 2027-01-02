namespace Urd.Core.Preferences;

// Ignore exact source paths, directory subtrees, or instruction filename groups.
public sealed record SourceIgnoreRules {
  public static IReadOnlyList<string> InstructionFilenames { get; } = Array.AsReadOnly<string>([
    "AGENTS.md", "APPEND_SYSTEM.md", "AGENT_INSTRUCTIONS.md", "AGENT_INSTRUCTION.md",
    "INSTRUCTIONS_FOR_AGENTS.md", "CLAUDE.md", "GEMINI.md"
  ]);

  private static readonly StringComparer pathComparer = OperatingSystem.IsWindows()
      ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
  private static readonly StringComparison pathComparison = OperatingSystem.IsWindows()
      ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

  public string[] Instructions { get; init; } = [];
  public string[] Skills { get; init; } = [];
  public string[] InstructionIncludes { get; init; } = [];
  public string[] SkillIncludes { get; init; } = [];
  public string[] Filenames { get; init; } = ["CLAUDE.md", "GEMINI.md"];

  public bool IsIgnored(string path, bool skill) {
    ArgumentNullException.ThrowIfNull(path);
    if (!skill && Filenames.Length > 0) {
      string name = FilenameKey(Path.GetFileName(path));
      if (Filenames.Any(filename => FilenameMatches(filename, name)))
        return true;
    }

    string[] roots = skill ? Skills : Instructions;
    if (roots.Length == 0 || !Path.IsPathFullyQualified(path))
      return false;
    string fullPath = FullPath(path);
    int ignoredLength = LongestMatch(fullPath, roots);
    int includedLength = LongestMatch(fullPath, skill ? SkillIncludes : InstructionIncludes);
    return ignoredLength >= 0 && ignoredLength > includedLength;
  }

  internal SourceIgnoreRules WithPathSelection(string path, bool skill, bool included) {
    string[] excluded = WithoutSubtree(skill ? Skills : Instructions, path);
    string[] includedPaths = WithoutSubtree(skill ? SkillIncludes : InstructionIncludes, path);
    bool inheritsExclusion = LongestMatch(path, excluded) > LongestMatch(path, includedPaths);
    if (included && inheritsExclusion)
      includedPaths = [.. includedPaths, path];
    if (!included && !inheritsExclusion)
      excluded = [.. excluded, path];
    return skill ? this with { Skills = excluded, SkillIncludes = includedPaths }
        : this with { Instructions = excluded, InstructionIncludes = includedPaths };
  }

  internal SourceIgnoreRules WithoutPathRule(string path, bool skill, bool include) {
    string[] includes = skill ? SkillIncludes : InstructionIncludes;
    string[] excludes = skill ? Skills : Instructions;
    string[] current = include ? includes : excludes;
    if (!current.Contains(path, pathComparer))
      return this;
    string[] remaining = current.Where(entry => !pathComparer.Equals(entry, path)).ToArray();
    return (skill, include) switch {
      (true, true) => this with { SkillIncludes = remaining },
      (true, false) => this with { Skills = remaining },
      (false, true) => this with { InstructionIncludes = remaining },
      _ => this with { Instructions = remaining }
    };
  }

  internal SourceIgnoreRules WithFilenameIgnore(string filename, bool ignored) {
    bool alreadyIgnored = Filenames.Contains(filename, StringComparer.Ordinal);
    if (alreadyIgnored == ignored)
      return this;
    return this with {
      Filenames = ignored ? [.. Filenames, filename] : Filenames.Where(entry => entry != filename).ToArray()
    };
  }

  public SourceIgnoreRules Normalize() {
    ArgumentNullException.ThrowIfNull(Filenames);
    return new() {
      Instructions = NormalizePaths(Instructions),
      Skills = NormalizePaths(Skills),
      InstructionIncludes = NormalizePaths(InstructionIncludes),
      SkillIncludes = NormalizePaths(SkillIncludes),
      Filenames = Filenames.Select(NormalizeFilename).Distinct(StringComparer.Ordinal).ToArray()
    };
  }

  private static string[] NormalizePaths(string[] paths) {
    ArgumentNullException.ThrowIfNull(paths);
    return paths.Select(NormalizePath).Distinct(pathComparer).ToArray();
  }

  internal static string NormalizePath(string path) {
    if (string.IsNullOrWhiteSpace(path) || path.Any(char.IsControl) || !Path.IsPathFullyQualified(path))
      throw new ArgumentException("Source ignore paths must be fully qualified and contain no control characters.", nameof(path));
    try {
      return FullPath(path);
    } catch (Exception failure) when (failure is NotSupportedException or PathTooLongException) {
      throw new ArgumentException("Source ignore paths must be valid file or directory paths.", nameof(path), failure);
    }
  }

  private static string[] WithoutSubtree(string[] paths, string path) =>
      paths.Where(entry => !IsAtOrBelow(entry, path)).ToArray();

  private static int LongestMatch(string path, string[] roots) => roots
      .Where(Path.IsPathFullyQualified).Select(FullPath)
      .Where(root => IsAtOrBelow(path, root)).Select(root => root.Length).DefaultIfEmpty(-1).Max();

  private static string FullPath(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

  internal static bool IsAtOrBelow(string path, string root) => path.StartsWith(root, pathComparison) &&
      (path.Length == root.Length || Path.EndsInDirectorySeparator(root) ||
       path[root.Length] == Path.DirectorySeparatorChar);

  internal static string NormalizeFilename(string filename) {
    if (filename is not null) {
      string key = FilenameKey(filename);
      string? label = InstructionFilenames.FirstOrDefault(name => FilenameMatches(name, key));
      if (label is not null)
        return label;
    }
    throw new ArgumentException("Select a supported instruction filename.", nameof(filename));
  }

  private static string FilenameKey(string filename) => filename.Replace('-', '_');

  private static bool FilenameMatches(string filename, string key) =>
      string.Equals(FilenameKey(filename), key, StringComparison.OrdinalIgnoreCase);
}
