using System.Runtime.InteropServices;
using System.Text;
using Windows.Win32;
using Windows.Win32.Storage.FileSystem;

namespace Urd.Core.Tools;

// The stage has already been flushed. Do not report success until the rename is durable.
internal static class DurableCookieReplacement {
  internal static void Move(string staging, string path) {
    if (OperatingSystem.IsWindowsVersionAtLeast(10)) {
      const MOVE_FILE_FLAGS flags = MOVE_FILE_FLAGS.MOVEFILE_REPLACE_EXISTING | MOVE_FILE_FLAGS.MOVEFILE_WRITE_THROUGH;
      if (!PInvoke.MoveFileEx(staging, path, flags))
        throw new IOException("Cookie replacement failed.");
      return;
    }
    if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
      throw new PlatformNotSupportedException();
    byte[] directoryPath = Encoding.UTF8.GetBytes(Path.GetDirectoryName(Path.GetFullPath(path))! + '\0');
    int directory = open(directoryPath, 0);
    if (directory < 0)
      throw new IOException("Cookie directory could not be opened.");
    try {
      File.Move(staging, path, overwrite: true);
      if (fsync(directory) != 0)
        throw new IOException("Cookie directory could not be flushed.");
    } finally {
      _ = close(directory);
    }
  }

  [DllImport("libc", SetLastError = true)]
  private static extern int open(byte[] path, int flags);

  [DllImport("libc", SetLastError = true)]
  private static extern int fsync(int fd);

  [DllImport("libc")]
  private static extern int close(int fd);
}
