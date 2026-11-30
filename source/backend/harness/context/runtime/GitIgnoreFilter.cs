using System.Text;
using System.Text.RegularExpressions;

namespace Urd.Core.Context;

// One instance represents one catalog root. Invalidate when an ignore file changes or
// watcher coverage is lost; the caller must reconcile existing catalog rows as well.
internal sealed class GitIgnoreFilter {
  private const int maxCachedScopes = 8192;
  private static readonly StringComparer pathNames = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
  private static readonly string[] ignoreNames = [".fdignore", ".ignore", ".gitignore"];
  private readonly string root;
  private readonly object gate = new();
  private readonly Dictionary<string, Scope> scopes = new(pathNames);

  internal GitIgnoreFilter(string root) {
    this.root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
  }

  internal static bool IsRuleFile(string path) => ignoreNames.Contains(Path.GetFileName(path), pathNames);

  internal void Invalidate() {
    lock (gate)
      scopes.Clear();
  }

  // Callers supply full paths below this catalog root. Check the parent first: a negated
  // rule cannot bring a file back if fd never reaches its directory.
  internal bool IsIgnored(string path, bool isDirectory) {
    lock (gate)
      return Matches(ParentScope(path), path, isDirectory);
  }

  internal bool IsInIgnoredDirectory(string path) {
    lock (gate)
      return ParentScope(path).Excluded;
  }

  private Scope ParentScope(string path) {
    if (scopes.Count >= maxCachedScopes)
      scopes.Clear();
    return GetScope(Path.GetDirectoryName(path)!);
  }

  private Scope GetScope(string directory) {
    if (scopes.TryGetValue(directory, out Scope? scope))
      return scope;

    Scope? parent = pathNames.Equals(directory, root) ? null : GetScope(Path.GetDirectoryName(directory)!);
    if (parent is not null && Matches(parent, directory, isDirectory: true))
      scope = new(null, [], Excluded: true);
    else
      scope = new(parent, ignoreNames.Select(name => ReadRules(directory, name)).ToArray(), Excluded: false);
    scopes.Add(directory, scope);
    return scope;
  }

  private static bool Matches(Scope scope, string path, bool isDirectory) {
    if (scope.Excluded)
      return true;
    // fd prefers source type first (.fdignore, .ignore, then .gitignore), then the
    // nearest matching file of that type, then the last match in that file.
    for (int kind = 0; kind < ignoreNames.Length; kind++) {
      for (Scope? current = scope; current is not null; current = current.Parent) {
        foreach (Rule rule in current.Rules[kind]) {
          if ((!rule.DirectoryOnly || isDirectory) && rule.AppliesTo(path))
            return !rule.Negated;
        }
      }
    }
    return false;
  }

  private static Rule[] ReadRules(string directory, string name) {
    string path = Path.Combine(directory, name);
    if (InstructionResourceCatalogWatch.Entry(path) != FileAttributes.Normal)
      return [];
    try {
      return File.ReadAllLines(path).Reverse().Select(line => Rule.Parse(directory, line)).OfType<Rule>().ToArray();
    } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
      return [];
    }
  }

  private sealed record Scope(Scope? Parent, Rule[][] Rules, bool Excluded);

  private sealed class Rule(string directory, Regex pattern, bool nameOnly, bool directoryOnly, bool negated) {
    internal bool DirectoryOnly { get; } = directoryOnly;
    internal bool Negated { get; } = negated;

    internal bool AppliesTo(string path) {
      string candidate = nameOnly ? Path.GetFileName(path) : Path.GetRelativePath(directory, path).Replace('\\', '/');
      return pattern.IsMatch(candidate);
    }

    internal static Rule? Parse(string directory, string line) {
      // Unescaped trailing spaces are ignored; escaped spaces are retained by GlobRegex.
      while (line.EndsWith(' ')) {
        int slash = line.Length - 2;
        while (slash >= 0 && line[slash] == '\\')
          slash--;
        if ((line.Length - 2 - slash) % 2 != 0)
          break;
        line = line[..^1];
      }
      if (line.Length == 0 || line[0] == '#')
        return null;
      bool negated = line[0] == '!';
      if (negated)
        line = line[1..];
      bool directoryOnly = line.EndsWith('/');
      if (directoryOnly)
        line = line[..^1];
      bool anchored = line.StartsWith('/');
      if (anchored)
        line = line[1..];
      if (line.Length == 0)
        return null;
      bool nameOnly = !anchored && !line.Contains('/');
      try {
        return new(directory, new Regex("\\A" + GlobRegex(line) + "\\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking),
            nameOnly, directoryOnly, negated);
      } catch (Exception exception) when (exception is ArgumentException or NotSupportedException) {
        // Ignore invalid patterns and patterns outside the bounded matcher.
        return null;
      }
    }

    private static string GlobRegex(string glob) {
      var result = new StringBuilder();
      int i = -1;
      while (++i < glob.Length) {
        char c = glob[i];
        if (c == '\\' && i + 1 < glob.Length) {
          result.Append(Regex.Escape(glob[++i].ToString()));
        } else if (c == '*') {
          int start = i;
          while (i + 1 < glob.Length && glob[i + 1] == '*')
            i++;
          bool doubleStar = i > start && (start == 0 || glob[start - 1] == '/') &&
              (i + 1 == glob.Length || glob[i + 1] == '/');
          if (doubleStar && i + 1 < glob.Length) {
            result.Append("(?:[^/]+/)*");
            i++;
          } else {
            result.Append(doubleStar ? ".*" : "[^/]*");
          }
        } else if (c == '?') {
          result.Append("[^/]");
        } else if (c == '[') {
          int end = i + 1;
          if (end < glob.Length && glob[end] is '!' or '^')
            end++;
          if (end < glob.Length && glob[end] == ']')
            end++;
          while (end < glob.Length && glob[end] != ']')
            end++;
          if (end == glob.Length) {
            result.Append("\\[");
          } else {
            string content = glob[(i + 1)..end];
            if (content.StartsWith('!'))
              content = "^" + content[1..];
            content = content.Replace("\\", "\\\\");
            if (content.StartsWith(']'))
              content = "\\]" + content[1..];
            else if (content.StartsWith("^]", StringComparison.Ordinal))
              content = "^\\]" + content[2..];
            result.Append('[').Append(content).Append("-[/]]");
            i = end;
          }
        } else {
          result.Append(Regex.Escape(c.ToString()));
        }
      }
      return result.ToString();
    }
  }
}
