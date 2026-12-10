namespace Urd.Server;

internal static class BuildHostRestore {
  // The caller holds the profile lease until the restored state is committed.
  internal static void Database(string dataRoot, string backupPath) {
    string database = Path.Combine(dataRoot, "urd.sqlite");
    string temporary = database + ".restore-" + Guid.NewGuid().ToString("N");
    try {
      var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
      if (!OperatingSystem.IsWindows())
        options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
      using (var source = File.OpenRead(backupPath))
      using (var destination = new FileStream(temporary, options)) {
        source.CopyTo(destination);
        destination.Flush(flushToDisk: true);
      }
      File.Delete(database + "-wal");
      File.Delete(database + "-shm");
      File.Move(temporary, database, overwrite: true);
    } finally {
      File.Delete(temporary);
    }
  }
}
