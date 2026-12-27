using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;

namespace Urd.Core.Tools;

// Identifies an already-opened file rather than trusting a mutable pathname.
internal static class OpenedFilePath {
  internal static string? Resolve(SafeFileHandle handle) {
    if (OperatingSystem.IsWindowsVersionAtLeast(10)) {
      Span<char> buffer = stackalloc char[512];
      uint length = PInvoke.GetFinalPathNameByHandle(handle, buffer, 0);
      if (length >= buffer.Length && length <= 32768) {
        buffer = new char[length];
        length = PInvoke.GetFinalPathNameByHandle(handle, buffer, 0);
      }
      if (length == 0 || length >= buffer.Length)
        return null;
      string path = new(buffer[..(int)length]);
      if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        return @"\\" + path[8..];
      return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : null;
    }
    if (OperatingSystem.IsLinux()) {
      // procfs exposes the kernel's path for this descriptor. The calling FileStream owns
      // the handle for this entire synchronous lookup; only its numeric identifier is needed.
#pragma warning disable S3869
      string descriptor = $"/proc/self/fd/{handle.DangerousGetHandle()}";
#pragma warning restore S3869
      return new FileInfo(descriptor).LinkTarget;
    }
    if (OperatingSystem.IsMacOS()) {
      const int getPath = 50; // F_GETPATH
      var buffer = new byte[1024];
      int result = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
          ? GetPathArm64(handle, getPath, 0, 0, 0, 0, 0, 0, buffer)
          : GetPath(handle, getPath, buffer);
      if (result == -1)
        return null;
      int length = Array.IndexOf(buffer, (byte)0);
      return length < 0 ? null : Encoding.UTF8.GetString(buffer, 0, length);
    }
    return null;
  }

  [DllImport("libc", EntryPoint = "fcntl")]
  private static extern int GetPath(SafeFileHandle handle, int command, [Out] byte[] path);

  // Darwin arm64 passes variadic arguments on the stack. Fill x2–x7 before the output pointer.
  [DllImport("libc", EntryPoint = "fcntl")]
  private static extern int GetPathArm64(SafeFileHandle handle, int command,
      nint x2, nint x3, nint x4, nint x5, nint x6, nint x7, [Out] byte[] path);
}
