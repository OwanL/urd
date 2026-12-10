using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Urd.Core.Tools;

// The sidecar contains bearer credentials. Access is limited to the current user,
// but not to this process or protected against administrators.
internal static class SessionCookieFile {
  private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

  internal static FileStream OpenRead(string path) {
    DeleteLegacyStage(path);
    if (OperatingSystem.IsWindows()) {
      FileSecurity security = CurrentUserSecurity();
      FileStream stream = new FileInfo(path).Create(FileMode.Open,
          FileSystemRights.Read | FileSystemRights.ChangePermissions | FileSystemRights.Synchronize,
          FileShare.Read, 4096, FileOptions.None, security);
      try {
        stream.SetAccessControl(security);
        return stream;
      } catch {
        stream.Dispose();
        throw;
      }
    }
    var unixStream = File.OpenRead(path);
    try {
      File.SetUnixFileMode(unixStream.SafeFileHandle, OwnerOnly);
      return unixStream;
    } catch {
      unixStream.Dispose();
      throw;
    }
  }

  internal static void Write(string path, string contents) {
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    DeleteLegacyStage(path);
    string staging = path + "." + Guid.NewGuid().ToString("N") + ".staging";
    bool created = false;
    try {
      using (var stream = CreateStage(staging)) {
        created = true;
        using var writer = new StreamWriter(stream);
        writer.Write(contents);
      }
      File.Move(staging, path, overwrite: true);
    } finally {
      if (created)
        DeleteStage(staging);
    }
  }

  private static FileStream CreateStage(string path) {
    if (OperatingSystem.IsWindows())
      return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write | FileSystemRights.Synchronize,
          FileShare.None, 4096, FileOptions.None, CurrentUserSecurity());
    return new FileStream(path, new FileStreamOptions {
      Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = OwnerOnly
    });
  }

  [SupportedOSPlatform("windows")]
  private static FileSecurity CurrentUserSecurity() {
    using var identity = WindowsIdentity.GetCurrent();
    var user = identity.User ?? throw new InvalidOperationException("The current Windows user has no security identifier.");
    var security = new FileSecurity();
    security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
    security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
    return security;
  }

  private static void DeleteLegacyStage(string path) => DeleteStage(path + ".staging");

  private static void DeleteStage(string path) {
    try {
      File.Delete(path);
    } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
      // A stale stage is disposable; never read it or report its contents.
    }
  }
}
