using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Urd.Core.Tools;

// Qualifies regular Linux files and supplies atomic rename with no copy or overwrite fallback.
internal static class AtomicSaveLinux {
  private const int currentDirectory = -100;
  private const int noFollow = 0x100;
  private const int emptyPath = 0x1000;
  private const uint basicStats = 0x7ff;
  private const int readWriteNonblockingNoFollow = 2 | 0x800 | 0x20000 | 0x80000;
  private const uint fsGetFlags = 0x80086601; // FS_IOC_GETFLAGS on Linux x64.
  private const uint fsFiemap = 0xc020660b; // FS_IOC_FIEMAP on Linux x64.
  private const uint fiemapXattr = 2; // FIEMAP_FLAG_XATTR.
  private const long extFamilyMagic = 0xef53; // Shared by ext2, ext3 and ext4.
  private const int storageFlags = 0x00080000 | 0x10000000; // Extents and inline data.
  private const int regularFile = 0x8000;
  private const int permissionBits = 0x1ff;
  private const int writeBits = 0x92;

  internal static SafeFileHandle? OpenOriginal(string path) {
    if (StatPath(currentDirectory, path, noFollow, basicStats, out LinuxStat info) != 0) {
      int error = Marshal.GetLastPInvokeError();
      if (error == 2) // ENOENT
        return null;
      throw Failure("Cannot inspect the save target", error);
    }
    CheckOrdinary(info);
    // If an outside writer changes the path after stat, never follow a link or block on a FIFO.
    int descriptor = open(path, readWriteNonblockingNoFollow);
    if (descriptor < 0)
      throw Failure("Cannot open the save target for writing");
    return new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
  }

  internal static FileSaveState Inspect(SafeFileHandle handle) {
    if (StatHandle(handle, "", emptyPath, basicStats, out LinuxStat info) != 0)
      throw Failure("Cannot inspect the save file");
    CheckOrdinary(info);
    if (RuntimeInformation.ProcessArchitecture == Architecture.X64)
      CheckExtAttributeStorage(handle);
    if (flistxattr(handle, IntPtr.Zero, 0) != 0
        || ioctl(handle, fsGetFlags, out int flags) != 0 || (flags & ~storageFlags) != 0)
      throw new IOException("Atomic saves cannot preserve extended attributes, ACLs or special flags on this filesystem.");
    ulong volume = ((ulong)info.DeviceMajor << 32) | info.DeviceMinor;
    return new FileSaveState(volume, info.Inode, info.ChangeSeconds, info.ChangeNanoseconds,
        (UnixFileMode)(info.Mode & permissionBits), info.Owner, info.Group);
  }

  internal static void CreateStagingDirectory(string path) {
    if (mkdir(path, 0x1c0) != 0) // 0700; no shareable staging bytes even with a liberal umask.
      throw Failure("Cannot create a private staging directory");
  }

  internal static void Publish(string stage, string path, bool replace) {
    if (renameat2(currentDirectory, stage, currentDirectory, path, replace ? 0u : 1u) != 0)
      throw Failure("Cannot publish the staged file");
  }

  private static void CheckExtAttributeStorage(SafeFileHandle handle) {
    if (fstatfs(handle, out LinuxFileSystem info) != 0)
      throw Failure("Cannot identify the save file's filesystem");
    // Overlayfs may store private attributes on otherwise ordinary copied-up files.
    if (info.Type != extFamilyMagic)
      return;
    // A count-only xattr map detects ext4 storage without listing names or reading values.
    var map = new Fiemap { Length = ulong.MaxValue, Flags = fiemapXattr };
    if (ioctl(handle, fsFiemap, ref map) != 0)
      throw Failure("Cannot check for extended attribute storage on the save file");
    if (map.MappedExtents != 0)
      throw new IOException("Atomic saves cannot replace a file with extended attribute storage.");
  }

  private static void CheckOrdinary(LinuxStat info) {
    if ((info.Mask & basicStats) != basicStats || info.Links != 1 || info.Attributes != 0
        || (info.Mode & ~permissionBits) != regularFile || (info.Mode & writeBits) == 0)
      throw new IOException("Atomic saves require an ordinary writable file with one link and no special attributes.");
  }

  private static IOException Failure(string action, int? error = null) =>
    new($"{action}: {new Win32Exception(error ?? Marshal.GetLastPInvokeError()).Message}");

  // The statx ABI has fixed offsets, independent of the native libc struct stat layout.
  [StructLayout(LayoutKind.Explicit, Size = 256)]
  private struct LinuxStat {
    [FieldOffset(0)] internal uint Mask;
    [FieldOffset(8)] internal ulong Attributes;
    [FieldOffset(16)] internal uint Links;
    [FieldOffset(20)] internal uint Owner;
    [FieldOffset(24)] internal uint Group;
    [FieldOffset(28)] internal ushort Mode;
    [FieldOffset(32)] internal ulong Inode;
    [FieldOffset(96)] internal long ChangeSeconds;
    [FieldOffset(104)] internal uint ChangeNanoseconds;
    [FieldOffset(136)] internal uint DeviceMajor;
    [FieldOffset(140)] internal uint DeviceMinor;
  }

  // Linux x64 struct statfs; only f_type is needed.
  [StructLayout(LayoutKind.Explicit, Size = 120)]
  private struct LinuxFileSystem {
    [FieldOffset(0)] internal long Type;
  }

  // Linux fiemap header; zero start and extent capacity request just a count.
  [StructLayout(LayoutKind.Explicit, Size = 32)]
  private struct Fiemap {
    [FieldOffset(8)] internal ulong Length;
    [FieldOffset(16)] internal uint Flags;
    [FieldOffset(20)] internal uint MappedExtents;
  }

  [DllImport("libc", EntryPoint = "statx", SetLastError = true, BestFitMapping = false, ThrowOnUnmappableChar = true)]
  private static extern int StatPath(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
      int flags, uint mask, out LinuxStat info);

  [DllImport("libc", EntryPoint = "statx", SetLastError = true, BestFitMapping = false, ThrowOnUnmappableChar = true)]
  private static extern int StatHandle(SafeFileHandle descriptor, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
      int flags, uint mask, out LinuxStat info);

  [DllImport("libc", SetLastError = true, BestFitMapping = false, ThrowOnUnmappableChar = true)]
  private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

  [DllImport("libc", SetLastError = true)]
  private static extern nint flistxattr(SafeFileHandle descriptor, IntPtr names, nuint size);

  [DllImport("libc", SetLastError = true)]
  private static extern int ioctl(SafeFileHandle descriptor, nuint request, out int flags);

  [DllImport("libc", SetLastError = true)]
  private static extern int ioctl(SafeFileHandle descriptor, nuint request, ref Fiemap map);

  [DllImport("libc", SetLastError = true)]
  private static extern int fstatfs(SafeFileHandle descriptor, out LinuxFileSystem info);

  [DllImport("libc", SetLastError = true, BestFitMapping = false, ThrowOnUnmappableChar = true)]
  private static extern int mkdir([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

  [DllImport("libc", SetLastError = true, BestFitMapping = false, ThrowOnUnmappableChar = true)]
  private static extern int renameat2(int sourceDirectory, [MarshalAs(UnmanagedType.LPUTF8Str)] string source,
      int targetDirectory, [MarshalAs(UnmanagedType.LPUTF8Str)] string target, uint flags);
}
