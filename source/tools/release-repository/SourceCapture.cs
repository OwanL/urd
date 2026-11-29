namespace ReleaseRepository;

// Only accept the standalone source layout produced by capture-source.mjs, never an installed copy.
internal sealed class SourceCapture {
  private static readonly string[] directories = ["docs", "scripts", "source"];
  private static readonly string[] files = [
    ".editorconfig", ".gitattributes", ".gitignore", "AGENTS.md", "Build.cmd", "Build.sh", "LICENSE",
    "Package.cmd", "Package.sh", "README.md", "Run Staged Build.cmd", "Start.sh"
  ];

  public string Root { get; }
  public List<string> Paths { get; } = [];

  public SourceCapture(string root) {
    Root = Path.GetFullPath(root);
    var directory = new DirectoryInfo(Root);
    RejectLink(directory);
    var entries = directory.GetFileSystemInfos();
    var names = entries.Select(entry => entry.Name).ToHashSet(StringComparer.Ordinal);
    if (!names.SetEquals(directories.Concat(files)))
      throw new InvalidDataException("Expected a fresh source-only capture without an existing .git, runtime or profile.");

    foreach (var entry in entries) {
      RejectLink(entry);
      if (entry is DirectoryInfo child && directories.Contains(entry.Name, StringComparer.Ordinal))
        Collect(child);
      else if (entry is FileInfo && files.Contains(entry.Name, StringComparer.Ordinal))
        Paths.Add(entry.Name);
      else
        throw new InvalidDataException($"Unexpected source input: {entry.Name}");
    }
  }

  private void Collect(DirectoryInfo directory) {
    foreach (var entry in directory.EnumerateFileSystemInfos()) {
      RejectLink(entry);
      if (entry.Name.Equals(".git", StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException($"Unexpected nested repository: {entry.FullName}");
      var path = Path.GetRelativePath(Root, entry.FullName).Replace(Path.DirectorySeparatorChar, '/');
      if (entry is DirectoryInfo child)
        Collect(child);
      else if (path != "scripts/.urd-base")
        Paths.Add(path);
    }
  }

  private static void RejectLink(FileSystemInfo entry) {
    if ((entry.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 || entry.LinkTarget != null)
      throw new InvalidDataException($"Expected ordinary source files, not links or devices: {entry.FullName}");
  }
}
