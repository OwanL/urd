using System.Security.AccessControl;
using System.Security.Principal;

namespace Urd.Core.Tools;

// Owns an exclusive, private spill until its path is reported in a tool result.
internal sealed class SpillFile : IDisposable {
  private bool published;
  private bool disposed;
  public FileStream Stream { get; }
  public string Path { get; }

  public SpillFile(string path, FileOptions options = FileOptions.Asynchronous) {
    // Windows ACL creation returns a handle-backed stream without a usable Name.
    Path = System.IO.Path.GetFullPath(path);
    if (!OperatingSystem.IsWindows()) {
      Stream = new FileStream(Path, new FileStreamOptions {
        Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.Read, Options = options,
        UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
      });
      return;
    }
    using var identity = WindowsIdentity.GetCurrent();
    var user = identity.User ?? throw new InvalidOperationException("The current Windows user has no security identifier.");
    var security = new FileSecurity();
    security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
    security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
    Stream = new FileInfo(Path).Create(FileMode.CreateNew, FileSystemRights.Write | FileSystemRights.Synchronize,
        FileShare.Read, 4096, options, security);
  }

  public void Publish() => published = true;

  public void Dispose() {
    if (disposed)
      return;
    disposed = true;
    Close(Stream, Path, published);
  }

  // A failed final flush prevents BashCommand from returning even a partial result.
  internal static void Close(FileStream stream, string path, bool published) {
    bool keep = false;
    try {
      stream.Dispose();
      keep = published;
    } finally {
      if (!keep)
        File.Delete(path);
    }
  }
}
