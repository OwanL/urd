using System.Runtime.InteropServices;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

public sealed class WebBrowserInstallTests {
  [Fact]
  public async Task PackagedPlaywrightDeterminesCachedExecutable() {
    bool supported = OperatingSystem.IsWindows() ||
        (OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.X64) ||
        (OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64);
    if (!supported)
      return;

    string cache = Path.Combine(Path.GetTempPath(), $"urd-browser-test-{Guid.NewGuid():N}");
    string driver = Path.Combine(AppContext.BaseDirectory, ".playwright");
    var (platform, nodePath) = (OperatingSystem.IsWindows(), OperatingSystem.IsMacOS()) switch {
      (true, _) => ("win64", Path.Combine("win32_x64", "node.exe")),
      (_, true) => ("mac-arm64", Path.Combine("darwin-arm64", "node")),
      _ => ("linux-x64", Path.Combine("linux-x64", "node"))
    };
    string node = Path.Combine(driver, "node", nodePath);
    string package = Path.Combine(driver, "package");
    try {
      if (!OperatingSystem.IsWindows())
        Assert.True((File.GetUnixFileMode(node) & UnixFileMode.UserExecute) != 0, $"Packaged driver is not executable: {node}");
      string relative = await WebBrowserInstall.ResolveExecutableAsync(node, package, Path.Combine(cache, "probe"), CancellationToken.None);
      string revision = relative.Split(Path.DirectorySeparatorChar)[0]["chromium-".Length..];
      string executable = Path.Combine(cache, $"playwright-{platform}-{revision}", relative);
      Directory.CreateDirectory(Path.GetDirectoryName(executable)!);
      await File.WriteAllTextAsync(executable, "fixture");

      Assert.Equal(executable, await WebBrowserInstall.EnsureAsync(cache, null, CancellationToken.None));
      File.Delete(executable);
      IOException error = await Assert.ThrowsAsync<IOException>(() => WebBrowserInstall.EnsureAsync(cache, null, CancellationToken.None));
      Assert.Contains("incomplete", error.Message);
    } finally {
      if (Directory.Exists(cache))
        Directory.Delete(cache, recursive: true);
    }
  }

  [Fact]
  public async Task DriverFailureNamesMissingSystemLibrary() {
    if (!OperatingSystem.IsLinux())
      return;

    DirectoryInfo staging = Directory.CreateTempSubdirectory("urd-driver-");
    try {
      string node = Path.Combine(staging.FullName, "node");
      await File.WriteAllTextAsync(node, """
          #!/bin/sh
          echo 'node: error while loading shared libraries: libatomic.so.1: cannot open shared object file: No such file or directory' >&2
          exit 127
          """);
      File.SetUnixFileMode(node, UnixFileMode.UserRead | UnixFileMode.UserExecute);
      var error = await Assert.ThrowsAsync<IOException>(() =>
        WebBrowserInstall.ResolveExecutableAsync(node, staging.FullName, staging.FullName, CancellationToken.None));
      Assert.Contains("missing system library libatomic.so.1", error.Message);
    } finally {
      staging.Delete(recursive: true);
    }
  }

  [Fact]
  public void RejectsPathsOutsideTheStagingDirectory() {
    string staging = Path.Combine(Path.GetTempPath(), "urd-staging");
    Assert.Throws<IOException>(() => WebBrowserInstall.RelativeExecutable(staging, Path.Combine(staging, "..", "chromium-123", "chrome")));
    Assert.Throws<IOException>(() => WebBrowserInstall.RelativeExecutable(staging, Path.Combine(staging, "chromium-123", "..", "chrome")));
    Assert.Throws<IOException>(() => WebBrowserInstall.RelativeExecutable(staging, Path.Combine(staging, "chromium-bad", "chrome")));
  }

  [Fact]
  public async Task CancellationDoesNotCreateCache() {
    string cache = Path.Combine(Path.GetTempPath(), $"urd-browser-test-{Guid.NewGuid():N}");
    using var cancellation = new CancellationTokenSource();
    await cancellation.CancelAsync();
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WebBrowserInstall.EnsureAsync(cache, null, cancellation.Token));
    Assert.False(Directory.Exists(cache));
  }
}
