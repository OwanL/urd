using Urd.Core.Tools;

namespace Urd.Core.Preferences;

// Only resolve explicit selections. Stored defaults, session snapshots and replay keys keep their identity.
internal sealed record WorkingDirectorySelection(string Requested, string Resolved) {
  internal static WorkingDirectorySelection Open(string path) {
    string requested = PreferenceManager.NormalizeWorkingDirectory(path);
    try {
      string resolved = ToolPaths.Resolve(requested, requested);
      for (string? directory = resolved; directory is not null; directory = Path.GetDirectoryName(directory)) {
        if ((File.GetAttributes(directory) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
          throw new LinkedDirectoryException("Select the physical working directory, not a link or junction.");
      }
      return new(requested, resolved);
    } catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or NotSupportedException) {
      throw new LinkedDirectoryException("Could not resolve the working directory. Select the physical directory.", failure);
    }
  }

  internal string CheckRules(UserPreferences preferences) {
    if (Requested == Resolved)
      return Resolved;
    var rules = preferences.SourceIgnores;
    var protectedResources = preferences.ProtectedResources;
    var paths = rules.Instructions.Concat(rules.Skills).Concat(rules.InstructionIncludes).Concat(rules.SkillIncludes)
        .Concat(protectedResources.Instructions).Concat(protectedResources.Skills);
    foreach (string path in paths.Where(Path.IsPathFullyQualified)) {
      string rule = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
      if (SourceIgnoreRules.IsAtOrBelow(rule, Requested) ||
          (SourceIgnoreRules.IsAtOrBelow(Requested, rule) && !SourceIgnoreRules.IsAtOrBelow(Resolved, rule)))
        throw new LinkedDirectoryException("A source rule uses this linked path. Update the ignore, include or protection rule before selecting it.");
    }
    return Resolved;
  }
}
