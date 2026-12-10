namespace Urd.Server;

internal sealed record DirectoryListing(
    string? Path,
    string? ParentPath,
    IReadOnlyList<DirectoryEntry> Directories,
    bool Truncated,
    string? NextCursor) {
  internal const int MaximumEntries = 200;

  private static readonly Comparer<DirectoryEntry> entryComparer = Comparer<DirectoryEntry>.Create((left, right) => {
    int comparison = CompareNames(left.Name, right.Name);
    return comparison != 0 ? comparison : StringComparer.Ordinal.Compare(left.Path, right.Path);
  });

  private static int CompareNames(string left, string right) {
    int comparison = StringComparer.OrdinalIgnoreCase.Compare(left, right);
    return comparison != 0 ? comparison : StringComparer.Ordinal.Compare(left, right);
  }

  internal static DirectoryListing ForPath(string path, string? filter, string? after,
      CancellationToken cancellationToken) {
    string fullPath = System.IO.Path.GetFullPath(path);
    cancellationToken.ThrowIfCancellationRequested();
    FileAttributes attributes = File.GetAttributes(fullPath);
    if ((attributes & FileAttributes.Directory) == 0)
      throw new DirectoryNotFoundException();

    IEnumerable<string> directories = Directory.EnumerateDirectories(
        fullPath, "*", SearchOption.TopDirectoryOnly);
    return Create(fullPath, Directory.GetParent(fullPath)?.FullName,
        directories.Select(directoryPath => new DirectoryEntry(
            System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(directoryPath)), directoryPath)),
        filter, after, cancellationToken);
  }

  internal static DirectoryListing Roots(string? filter, string? after, CancellationToken cancellationToken) {
    cancellationToken.ThrowIfCancellationRequested();
    if (!OperatingSystem.IsWindows()) {
      string root = System.IO.Path.GetPathRoot(Environment.CurrentDirectory)!;
      return ForPath(root, filter, after, cancellationToken);
    }

    IEnumerable<DirectoryEntry> drives = DriveInfo.GetDrives()
        .Select(drive => new DirectoryEntry(drive.Name, drive.Name));
    return Create(null, null, drives, filter, after, cancellationToken);
  }

  private static DirectoryListing Create(string? path, string? parentPath,
      IEnumerable<DirectoryEntry> directories, string? filter, string? after, CancellationToken cancellationToken) {
    var entries = new SortedSet<DirectoryEntry>(entryComparer);
    bool truncated = false;
    foreach (DirectoryEntry entry in directories) {
      cancellationToken.ThrowIfCancellationRequested();
      if (filter is not null && !entry.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
        continue;

      if (after is not null && CompareNames(entry.Name, after) <= 0)
        continue;

      if (entries.Count < MaximumEntries) {
        entries.Add(entry);
        continue;
      }

      truncated = true;
      DirectoryEntry last = entries.Max!;
      if (entryComparer.Compare(entry, last) < 0) {
        entries.Remove(last);
        entries.Add(entry);
      }
    }

    cancellationToken.ThrowIfCancellationRequested();
    return new(path, parentPath, entries.ToArray(), truncated, truncated ? entries.Max!.Name : null);
  }
}

internal sealed record DirectoryEntry(string Name, string Path);
