using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Urd.Backend.Tests.Support;

// Elevated Windows runners can create files owned by Administrators. Discovery requires
// the individual user's SID on both the disposable profile and its exclusive lock.
internal static class TestProfileOwner {
  internal static void PrepareForDiscovery(string root) {
    if (!OperatingSystem.IsWindows())
      return;
    Set(new DirectoryInfo(root));
    var file = new FileInfo(Path.Combine(root, "urd.lock"));
    file.Open(FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None).Dispose();
    Set(file);
  }

  [SupportedOSPlatform("windows")]
  internal static void Set(FileSystemInfo entry) {
    using var identity = WindowsIdentity.GetCurrent();
    SecurityIdentifier owner = identity.User!;
    FileSystemSecurity access = entry is DirectoryInfo directory
        ? directory.GetAccessControl(AccessControlSections.Owner)
        : ((FileInfo)entry).GetAccessControl(AccessControlSections.Owner);
    if (owner.Equals(access.GetOwner(typeof(SecurityIdentifier))))
      return;
    access.SetOwner(owner);
    if (entry is DirectoryInfo folder)
      folder.SetAccessControl((DirectorySecurity)access);
    else
      ((FileInfo)entry).SetAccessControl((FileSecurity)access);
  }
}
