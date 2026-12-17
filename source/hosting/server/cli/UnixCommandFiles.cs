using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Urd.Server;

// Darwin arm64 uses different open flags and stat layout from Linux statx.
internal static class UnixCommandFiles {
  private const int Directory = 0x4000, Regular = 0x8000;

  internal static bool IsExecutable(string path) {
    const int execute = 1; // X_OK
    return File.Exists(path) && access(path, execute) == 0;
  }

  [DllImport("libc", BestFitMapping = false, ThrowOnUnmappableChar = true)]
  private static extern int access([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode);

  internal static bool OwnedPath(string path, bool directory) {
    if (!OperatingSystem.IsMacOS())
      return LinuxProfileLease.OwnedPath(path, directory);
    return lstat(path, out var info) == 0 && Matches(info, directory ? Directory : Regular);
  }

  internal static FileStream OpenRegularFile(string path) => OperatingSystem.IsMacOS()
      ? new FileStream(OpenChecked(path, Regular), FileAccess.Read)
      : LinuxProfileLease.OpenRegularFile(path);

  internal static string DirectoryId(string path) {
    if (lstat(path, out var info) != 0 || !Matches(info, Directory))
      throw new IOException("Cannot verify profile directory.");
    return $"{info.Device:x}.{info.Inode:x}";
  }

  internal static bool StillNamed(FileStream file, string path) =>
      fstat(file.SafeFileHandle, out var held) == 0 && lstat(path, out var current) == 0 && Matches(current, Regular) &&
      held.Device == current.Device && held.Inode == current.Inode;

  internal static bool TakeReleasedLease(FileStream file, string path) {
    const int exclusiveNonBlocking = 2 | 4;
    return flock(file.SafeFileHandle, exclusiveNonBlocking) == 0 && StillNamed(file, path);
  }

  internal static SafeFileHandle LockDirectory(string path) {
    if (!OperatingSystem.IsMacOS())
      return LinuxProfileLease.LockDirectory(path);
    var handle = OpenChecked(path, Directory);
    const int exclusiveNonBlocking = 2 | 4;
    if (flock(handle, exclusiveNonBlocking) == 0)
      return handle;
    handle.Dispose();
    throw new IOException();
  }

  private static SafeFileHandle OpenChecked(string path, int type) {
    const int noFollow = 0x100, nonBlocking = 4, closeOnExec = 0x1000000;
    var handle = new SafeFileHandle(open(path, noFollow | nonBlocking | closeOnExec), ownsHandle: true);
    if (handle.IsInvalid && Marshal.GetLastPInvokeError() == 2) {
      handle.Dispose();
      throw new FileNotFoundException();
    }
    if (!handle.IsInvalid && fstat(handle, out var info) == 0 && Matches(info, type))
      return handle;
    handle.Dispose();
    throw new IOException();
  }

  private static bool Matches(DarwinStat info, int type) {
    if ((info.Mode & 0xf012) != type || type == Regular && info.Links != 1)
      return false;
    return info.Owner == geteuid();
  }

  [StructLayout(LayoutKind.Explicit, Size = 144)]
  private struct DarwinStat {
    [FieldOffset(0)] internal int Device;
    [FieldOffset(4)] internal ushort Mode;
    [FieldOffset(6)] internal ushort Links;
    [FieldOffset(8)] internal ulong Inode;
    [FieldOffset(16)] internal uint Owner;
  }

  [DllImport("libc", BestFitMapping = false, ThrowOnUnmappableChar = true)]
  private static extern int lstat([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out DarwinStat info);

  [DllImport("libc", BestFitMapping = false, ThrowOnUnmappableChar = true, SetLastError = true)]
  private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

  [DllImport("libc")]
  private static extern int fstat(SafeFileHandle file, out DarwinStat info);

  [DllImport("libc")]
  private static extern uint geteuid();

  [DllImport("libc")]
  private static extern int flock(SafeFileHandle file, int operation);
}
