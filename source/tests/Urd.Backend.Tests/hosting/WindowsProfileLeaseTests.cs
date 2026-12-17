using System.Runtime.Versioning;
using Urd.Backend.Tests.Support;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

[SupportedOSPlatform("windows")]
public sealed class WindowsProfileLeaseTests {
  [Fact]
  public void DirectoryIdentityResolvesAliasesAndRejectsReparsePoints() {
    if (!OperatingSystem.IsWindows())
      return;

    using var database = new TemporaryDatabase("urd-profile-lease");
    string root = Path.GetDirectoryName(database.Path)!;
    string profile = Path.Combine(root, "profile");
    Directory.CreateDirectory(profile);
    string identity = WindowsProfileLease.Identity(profile);
    Assert.Equal(identity, WindowsProfileLease.Identity(Path.Combine(root, ".", "profile")));
    Assert.Equal(identity, WindowsProfileLease.Identity(Path.Combine(root, "PROFILE")));

    string alias = Path.Combine(root, "alias");
    try {
      Directory.CreateSymbolicLink(alias, profile);
    } catch (Exception error) when (error is UnauthorizedAccessException or IOException or PlatformNotSupportedException) {
      return;
    }
    Assert.Throws<IOException>(() => WindowsProfileLease.Identity(alias));
  }

  [Fact]
  public void OpenRegularFileReadsOwnedFilesAndRejectsReparsePoints() {
    if (!OperatingSystem.IsWindows())
      return;

    using var database = new TemporaryDatabase("urd-profile-lease");
    string root = Path.GetDirectoryName(database.Path)!;
    string target = Path.Combine(root, "target.log");
    File.WriteAllText(target, "profile log");
    using (var log = WindowsProfileLease.OpenRegularFile(target)) {
      using var reader = new StreamReader(log);
      Assert.Equal("profile log", reader.ReadToEnd());
    }

    string alias = Path.Combine(root, "linked.log");
    try {
      File.CreateSymbolicLink(alias, target);
    } catch (Exception error) when (error is UnauthorizedAccessException or IOException or PlatformNotSupportedException) {
      return;
    }
    Assert.Throws<IOException>(() => WindowsProfileLease.OpenRegularFile(alias));
  }

  [Fact]
  public void OwnsRejectsSharedAndReadOnlyHandles() {
    if (!OperatingSystem.IsWindows())
      return;

    using var database = new TemporaryDatabase("urd-profile-lease");
    string root = Path.GetDirectoryName(database.Path)!;
    string path = Path.Combine(root, "urd.lock");
    using (var shared = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite))
      Assert.False(WindowsProfileLease.Owns(root, Environment.ProcessId, Descriptor(shared), hostLease: false));

    using (var readOnly = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
      Assert.False(WindowsProfileLease.Owns(root, Environment.ProcessId, Descriptor(readOnly), hostLease: false));
  }

  [Fact]
  public void LeaseIdentityCanBeReadWhileExclusiveAndReleaseOnlyAcquiresTheOriginalFile() {
    if (!OperatingSystem.IsWindows())
      return;

    using var database = new TemporaryDatabase("urd-profile-lease");
    string root = Path.GetDirectoryName(database.Path)!;
    string path = Path.Combine(root, "urd.lock");
    string hostPath = Path.Combine(root, "urd-host.lock");
    using var lease = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
    using var hostLease = new FileStream(hostPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
    string identity = WindowsProfileLease.FileIdentity(path);
    Assert.Equal(identity, WindowsProfileLease.FileIdentity(path));

    int descriptor = Descriptor(lease);
    int hostDescriptor = Descriptor(hostLease);
    Assert.True(WindowsProfileLease.Owns(root, Environment.ProcessId, descriptor, hostLease: false));
    Assert.False(WindowsProfileLease.Owns(root, Environment.ProcessId, descriptor, hostLease: true));
    Assert.True(WindowsProfileLease.Owns(root, Environment.ProcessId, hostDescriptor, hostLease: true));
    Assert.False(WindowsProfileLease.Owns(root, Environment.ProcessId, hostDescriptor, hostLease: false));
    Assert.False(WindowsProfileLease.Owns(root, 0, descriptor, hostLease: false));
    Assert.False(WindowsProfileLease.Released(path, identity, out var blocked));
    Assert.Null(blocked);

    lease.Dispose();
    Assert.True(WindowsProfileLease.Released(path, identity, out var acquired));
    using (acquired!) {
      Assert.Equal(identity, WindowsProfileLease.FileIdentity(path));
      Assert.False(WindowsProfileLease.Released(path, identity, out var blockedAgain));
      Assert.Null(blockedAgain);
    }

    File.Move(path, path + ".old");
    using (var replacement = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
      Assert.False(WindowsProfileLease.Released(path, identity, out _));
    Assert.False(WindowsProfileLease.Released(path, identity, out _));
  }

  // The handle is transferred through the same low-32-bit protocol as discovery.
#pragma warning disable S3869
  private static int Descriptor(FileStream stream) =>
      unchecked((int)(uint)stream.SafeFileHandle.DangerousGetHandle().ToInt64());
#pragma warning restore S3869
}
