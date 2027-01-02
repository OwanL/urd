using Urd.Backend.Tests.Support;
using Urd.Core.Context;
using Xunit;

namespace Urd.Backend.Tests.Context;

public sealed class FdResourceScannerTests {
  [Theory]
  [InlineData("agents.MD", true)]
  [InlineData("AGENT-INSTRUCTION.md", true)]
  [InlineData("INSTRUCTIONS_FOR_AGENTS.md", true)]
  [InlineData("SKILL.md", true)]
  [InlineData("CLAUDE.md", true)]
  [InlineData("cLaUdE.Md", true)]
  [InlineData("GEMINI.md", true)]
  [InlineData("gEmInI.mD", true)]
  [InlineData("my-AGENTS.md", false)]
  public void MatchesResourceBasenames(string name, bool expected) =>
      Assert.Equal(expected, FdResourceScanner.IsResourcePath(Path.Combine("somewhere", name)));

  [Fact]
  public async Task FindsHiddenResourcesButHonorsGitignoreWithoutAGitRepository() {
    var root = Path.Combine(TestDirectories.Temp, $"urd-fd-{Guid.NewGuid():N}");
    try {
      Directory.CreateDirectory(Path.Combine(root, ".hidden"));
      Directory.CreateDirectory(Path.Combine(root, "output"));
      await File.WriteAllTextAsync(Path.Combine(root, ".gitignore"), "/output/\n/.hidden/*\n!/.hidden/skill.MD\n");
      await File.WriteAllTextAsync(Path.Combine(root, "output", "AGENTS.md"), "");
      await File.WriteAllTextAsync(Path.Combine(root, ".hidden", "AGENTS.md"), "");
      await File.WriteAllTextAsync(Path.Combine(root, ".hidden", "skill.MD"), "");
      await File.WriteAllTextAsync(Path.Combine(root, "AGENTS.md"), "");
      await File.WriteAllTextAsync(Path.Combine(root, "cLaUdE.Md"), "");
      await File.WriteAllTextAsync(Path.Combine(root, "gEmInI.mD"), "");
      var paths = await new FdResourceScanner().FindPathsAsync(root, CancellationToken.None);
      Assert.Equal(4, paths.Length);
      Assert.Contains(Path.Combine(root, ".hidden", "skill.MD"), paths);
      Assert.Contains(Path.Combine(root, "AGENTS.md"), paths);
      Assert.Contains(Path.Combine(root, "cLaUdE.Md"), paths);
      Assert.Contains(Path.Combine(root, "gEmInI.mD"), paths);
      Assert.DoesNotContain(Path.Combine(root, "output", "AGENTS.md"), paths);
    } finally {
      Directory.Delete(root, recursive: true);
    }
  }

  [Fact]
  public async Task ExcludesOnlyMountPathsRelativeToTheScanRoot() {
    var root = Path.Combine(TestDirectories.Temp, $"urd-fd-excludes-{Guid.NewGuid():N}");
    try {
      string[] directories = [
        Path.Combine(root, "proc"),
        Path.Combine(root, "safe", "proc"),
        Path.Combine(root, "remote", "share"),
        Path.Combine(root, "safe", "remote", "share")
      ];
      foreach (string directory in directories) {
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "AGENTS.md"), "");
      }
      var scan = new ResourceMountPolicy.Scan(root, ["proc", "remote/share"]);
      var paths = await new FdResourceScanner().ScanAsync(scan, CancellationToken.None);
      Assert.DoesNotContain(Path.Combine(root, "proc", "AGENTS.md"), paths);
      Assert.DoesNotContain(Path.Combine(root, "remote", "share", "AGENTS.md"), paths);
      Assert.Contains(Path.Combine(root, "safe", "proc", "AGENTS.md"), paths);
      Assert.Contains(Path.Combine(root, "safe", "remote", "share", "AGENTS.md"), paths);
      Assert.Equal(OperatingSystem.IsLinux(), FdResourceScanner.IncludesPath(scan, Path.Combine(root, "REMOTE", "share", "AGENTS.md")));
      Assert.Equal(paths.Order(StringComparer.Ordinal), directories.Select(directory => Path.Combine(directory, "AGENTS.md"))
          .Where(path => FdResourceScanner.IncludesPath(scan, path)).Order(StringComparer.Ordinal));
    } finally {
      if (Directory.Exists(root))
        Directory.Delete(root, recursive: true);
    }
  }

  [Fact]
  public async Task PrunesJunkDirectoriesBelowTheRootButNotTheRootItself() {
    var root = Path.Combine(TestDirectories.Temp, $"urd-fd-junk-{Guid.NewGuid():N}");
    try {
      string inside = Path.Combine(root, "bin", "workspace");
      foreach (string directory in new[] {
        Path.Combine(root, "obj"),
        Path.Combine(root, "objx"),
        Path.Combine(root, "node_modules", "dependency"),
        inside,
        Path.Combine(inside, "node_modules")
      }) {
        Directory.CreateDirectory(directory);
      }
      await File.WriteAllTextAsync(Path.Combine(root, "obj", "SKILL.md"), "");
      await File.WriteAllTextAsync(Path.Combine(root, "objx", "AGENTS.md"), "");
      await File.WriteAllTextAsync(Path.Combine(root, "node_modules", "dependency", "AGENTS.md"), "");
      await File.WriteAllTextAsync(Path.Combine(inside, "AGENTS.md"), "");
      await File.WriteAllTextAsync(Path.Combine(inside, "node_modules", "SKILL.md"), "");

      var paths = await new FdResourceScanner().FindPathsAsync(inside, CancellationToken.None);
      Assert.Equal([Path.Combine(inside, "AGENTS.md")], paths);
    } finally {
      Directory.Delete(root, recursive: true);
    }
  }

  [Fact]
  public void PrunesTheTempDirectoryOnlyBelowTheScanRoot() {
    string original = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
    CheckTempExclusion(original);
    CheckTempExclusion(Path.TrimEndingDirectorySeparator(TestDirectories.Temp));
  }

  private static void CheckTempExclusion(string temp) {
    string parent = Path.GetDirectoryName(temp)!;
    var junk = new[] { "$recycle.bin", "node_modules", "bin", "obj" };

    var above = FdResourceScanner.ExclusionGlobs(parent);
    Assert.All(junk, entry => Assert.Contains(entry, above));
    string name = Path.GetFileName(temp);
    Assert.Contains("/" + name, above.Select(System.Text.RegularExpressions.Regex.Unescape));
    if (!junk.Contains(name, StringComparer.OrdinalIgnoreCase))
      Assert.False(FdResourceScanner.IsExcluded(Path.Combine(parent, "other-project", name, "SKILL.md"), parent));
    Assert.True(FdResourceScanner.IsExcluded(Path.Combine(temp, "urd", "SKILL.md"), parent));
    Assert.True(FdResourceScanner.IsExcluded(temp, parent));

    foreach (string root in new[] { temp, Path.Combine(temp, "workspace") }) {
      var globs = FdResourceScanner.ExclusionGlobs(root);
      // One temp spelling can be nested under the other. Never exclude the scan root itself.
      Assert.All(junk, entry => Assert.Contains(entry, globs));
      Assert.DoesNotContain("/.", globs);
      Assert.False(FdResourceScanner.IsExcluded(Path.Combine(root, "SKILL.md"), root));
    }

    Assert.All(junk, name => Assert.True(
        FdResourceScanner.IsExcluded(Path.Combine(parent, name, "sub", "SKILL.md"), parent)));
    Assert.All(junk, name => Assert.False(
        FdResourceScanner.IsExcluded(Path.Combine(parent, name, "AGENTS.md"), Path.Combine(parent, name))));
  }

  [Fact]
  public void PlansLocalMountsAndPrunesVirtualAndRemoteMounts() {
    const string mounts = """
        1 0 8:1 / / rw - ext4 /dev/root rw
        2 1 0:2 / /proc rw - proc proc rw
        3 1 8:2 / /home rw - ext4 /dev/home rw
        4 3 0:3 / /home/remote rw - nfs server:/share rw
        5 4 8:3 / /home/remote/nested rw - ext4 /dev/nested rw
        6 1 0:4 / /run/user\040name rw - tmpfs tmpfs rw
        """;
    var plan = ResourceMountPolicy.Plan("/", mounts);
    Assert.Equal(new[] { "/", "/home" }, plan.Select(scan => scan.Root));
    Assert.Contains("proc", plan[0].Excludes);
    Assert.Contains("home", plan[0].Excludes);
    Assert.Contains("run/user name", plan[0].Excludes);
    Assert.Contains("remote", plan[1].Excludes);
    Assert.Empty(ResourceMountPolicy.Plan("/home/remote", mounts));
  }

  [Fact]
  public void PlansMacMountsWithoutMirrorsOrRemoteTrees() {
    const string mounts = """
        /dev/disk1s1 on / (apfs, sealed, local, read-only)
        /dev/disk1s2 on /System/Volumes/Data (apfs, local, journaled)
        /dev/disk2s1 on /Volumes/Work Drive (apfs, local, journaled)
        server:/share on /Volumes/Work Drive/remote (nfs, nodev, nosuid)
        /dev/disk3s1 on /Volumes/Work Drive/remote/nested (apfs, local)
        map auto_home on /System/Volumes/Data/home (autofs, automounted)
        /dev/disk4s1 on /Volumes/duplicate (apfs, local)
        /dev/disk5s1 on /Volumes/duplicate (apfs, local)
        """;
    var plan = ResourceMountPolicy.PlanMac("/", mounts);
    Assert.Equal(new[] { "/", "/Users", "/Volumes/Work Drive" }, plan.Select(scan => scan.Root));
    Assert.Contains("System/Volumes/Data", plan[0].Excludes);
    Assert.Contains("Users", plan[0].Excludes);
    Assert.Contains("Volumes/duplicate", plan[0].Excludes);
    Assert.Contains("remote", plan[2].Excludes);
    Assert.Empty(ResourceMountPolicy.PlanMac("/Volumes/Work Drive/remote", mounts));
    Assert.Empty(ResourceMountPolicy.PlanMac("/System/Volumes/Data/Users", mounts));
    Assert.Single(ResourceMountPolicy.PlanMac("/Users/person", mounts));
  }

  [Fact]
  public void RejectsMalformedMacMountInformation() {
    Assert.Throws<IOException>(() => ResourceMountPolicy.ParseMac("not mount output"));
    Assert.Throws<IOException>(() => ResourceMountPolicy.ParseMac(""));
  }

  [Fact]
  public void RejectsMalformedMountInformation() {
    Assert.Throws<IOException>(() => ResourceMountPolicy.Parse("not mountinfo"));
  }

  [Fact]
  public async Task HonorsCancellationBeforeStarting() {
    using var cancellation = new CancellationTokenSource();
    await cancellation.CancelAsync();
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new FdResourceScanner().FindPathsAsync(Path.GetTempPath(), cancellation.Token));
  }
}
