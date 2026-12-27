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
    TestProfileOwner.Set(Directory.CreateDirectory(profile));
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
    TestProfileOwner.Set(new FileInfo(target));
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
    TestProfileOwner.PrepareForDiscovery(root);
    using (var shared = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
      Assert.False(WindowsProfileLease.Owns(root, Environment.ProcessId, Descriptor(shared)));

    using (var readOnly = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
      Assert.False(WindowsProfileLease.Owns(root, Environment.ProcessId, Descriptor(readOnly)));
  }

  [Fact]
  public void LeaseIdentityRejectsTheHostLease() {
    if (!OperatingSystem.IsWindows())
      return;

    using var database = new TemporaryDatabase("urd-profile-lease");
    string root = Path.GetDirectoryName(database.Path)!;
    string path = Path.Combine(root, "urd.lock");
    string hostPath = Path.Combine(root, "urd-host.lock");
    TestProfileOwner.PrepareForDiscovery(root);
    File.WriteAllText(hostPath, "");
    TestProfileOwner.Set(new FileInfo(hostPath));
    using var lease = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    using var hostLease = new FileStream(hostPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    string identity = WindowsProfileLease.FileIdentity(path);
    Assert.Equal(identity, WindowsProfileLease.FileIdentity(path));

    int descriptor = Descriptor(lease);
    int hostDescriptor = Descriptor(hostLease);
    Assert.True(WindowsProfileLease.Owns(root, Environment.ProcessId, descriptor));
    Assert.False(WindowsProfileLease.Owns(root, Environment.ProcessId, hostDescriptor));
    Assert.False(WindowsProfileLease.Owns(root, 0, descriptor));
  }

  // The handle is transferred through the same low-32-bit protocol as discovery.
#pragma warning disable S3869
  private static int Descriptor(FileStream stream) =>
      unchecked((int)(uint)stream.SafeFileHandle.DangerousGetHandle().ToInt64());
#pragma warning restore S3869
}
