using LibGit2Sharp;

namespace ReleaseRepository;

internal static class ReleaseSeed {
  public static void Create(SourceCapture capture) {
    foreach (var level in new[] { ConfigurationLevel.ProgramData, ConfigurationLevel.System, ConfigurationLevel.Xdg, ConfigurationLevel.Global })
      GlobalSettings.SetConfigSearchPaths(level);

    // Same volume as the capture: publish a complete .git in one move, never replace one.
    string stage = Path.Combine(capture.Root, $".urd-seed-{Guid.NewGuid():N}");
    Directory.CreateDirectory(stage);
    try {
      Build(capture, stage);
      Directory.Move(stage, Path.Combine(capture.Root, ".git"));
    } finally {
      if (Directory.Exists(stage)) {
        // Loose Git objects may be read-only on Windows.
        if (OperatingSystem.IsWindows()) {
          foreach (string path in Directory.EnumerateFiles(stage, "*", SearchOption.AllDirectories))
            File.SetAttributes(path, FileAttributes.Normal);
        }
        Directory.Delete(stage, true);
      }
    }
  }

  private static void Build(SourceCapture capture, string stage) {
    // Start without git-init templates, hooks, inherited refs or an existing object store.
    foreach (string directory in new[] { "objects", "refs/heads", "refs/tags", "info" })
      Directory.CreateDirectory(Path.Combine(stage, directory));
    string config = "[core]\n\trepositoryformatversion = 0\n\tbare = false\n" + (OperatingSystem.IsWindows()
      ? "\tfilemode = false\n\tignorecase = true\n" : "\tfilemode = true\n");
    string configPath = Path.Combine(stage, "config");
    File.WriteAllText(Path.Combine(stage, "HEAD"), "ref: refs/heads/custom\n");
    File.WriteAllText(configPath, config);
    string empty = Path.Combine(stage, "no-host-defaults");
    File.WriteAllText(empty, "");
    string id;
    using (var repository = new Repository(stage, new RepositoryOptions { WorkingDirectoryPath = capture.Root })) {
      repository.Config.Set("core.attributesFile", empty.Replace('\\', '/'));
      repository.Config.Set("core.excludesFile", empty.Replace('\\', '/'));
      foreach (string path in capture.Paths)
        repository.Index.Add(path);
      repository.Index.Write();
      var tree = repository.ObjectDatabase.CreateTree(repository.Index);
      var release = new Signature("Urd Release", "release@urd.invalid", DateTimeOffset.FromUnixTimeSeconds(946684800));
      id = repository.ObjectDatabase.CreateCommit(release, release, "Packaged source\n", tree, [], false).Id.Sha;
    }

    File.Delete(empty);
    File.WriteAllText(configPath, config);
    File.WriteAllText(Path.Combine(stage, "refs/heads/custom"), id + "\n");
    File.WriteAllText(Path.Combine(stage, "refs/tags/urd-base"), id + "\n");
    File.Copy(Path.Combine(capture.Root, "scripts/release-git-exclude"), Path.Combine(stage, "info/exclude"));
  }
}
