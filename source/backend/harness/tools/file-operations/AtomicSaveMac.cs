using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Urd.Core.Tools;

internal static class AtomicSaveMac {
  private const int readWriteNonblockingNoFollow = 2 | 4 | 0x100 | 0x01000000; // Includes O_CLOEXEC.
  private const int permissionBits = 0x1ff;
  private const string quarantine = "com.apple.quarantine";

  internal static SafeFileHandle? OpenOriginal(string path) {
    // Intel macOS uses the suffixed symbols for 64-bit inodes; arm64 has only the modern ABI.
    DarwinStat info;
    int result = RuntimeInformation.ProcessArchitecture == Architecture.X64
        ? LStatIntel(path, out info) : lstat(path, out info);
    if (result != 0) {
      int error = Marshal.GetLastPInvokeError();
      if (error == 2) // ENOENT
        return null;
      throw Failure("Cannot inspect the save target", error);
    }
    CheckOrdinary(info);
    // No variadic mode argument is needed without O_CREAT, including on Apple silicon.
    int descriptor = open(path, readWriteNonblockingNoFollow);
    if (descriptor < 0)
      throw Failure("Cannot open the save target for writing");
    return new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
  }

  internal static FileSaveState Inspect(SafeFileHandle handle) {
    DarwinStat info;
    int result = RuntimeInformation.ProcessArchitecture == Architecture.X64
        ? FStatIntel(handle, out info) : fstat(handle, out info);
    if (result != 0)
      throw Failure("Cannot inspect the save file");
    CheckOrdinary(info);
    IntPtr acl = acl_get_fd(handle);
    if (acl != IntPtr.Zero) {
      _ = acl_free(acl);
      throw new IOException("Atomic saves cannot preserve a macOS ACL.");
    }
    // Darwin's acl_get_fd calls filesec_get_property(FILESEC_ACL), which reports ENOENT if absent.
    int error = Marshal.GetLastPInvokeError();
    if (error != 2)
      throw Failure("Cannot check the save file's ACL", error);
    return new FileSaveState(info.Device, info.Inode, info.ChangeSeconds, info.ChangeNanoseconds,
        (UnixFileMode)(info.Mode & permissionBits), info.Owner, info.Group, ReadQuarantine(handle));
  }

  private static void CheckOrdinary(DarwinStat info) {
    if (info.Links != 1 || info.Flags != 0 || (info.Mode & ~permissionBits) != 0x8000 || (info.Mode & 0x92) == 0)
      throw new IOException("Atomic saves require an ordinary writable file with one link and no special flags.");
  }

  // Never silently lose resource forks, provenance or other protected attributes. Preserve the
  // common quarantine marker as opaque bytes (base64 gives the snapshot value equality).
  private static string? ReadQuarantine(SafeFileHandle handle) {
    var names = new byte[quarantine.Length + 1];
    nint length = flistxattr(handle, names, (nuint)names.Length, 0);
    if (length == 0)
      return null;
    if (length != names.Length || !names.AsSpan().SequenceEqual("com.apple.quarantine\0"u8))
      throw new IOException("Atomic saves cannot preserve this file's extended attributes.");
    var value = new byte[4096];
    nint size = fgetxattr(handle, quarantine, value, (nuint)value.Length, 0, 0);
    if (size < 0 || size > value.Length)
      throw Failure("Cannot read the quarantine attribute");
    return Convert.ToBase64String(value, 0, (int)size);
  }

  internal static void RestoreMetadata(SafeFileHandle stage, FileSaveState snapshot) {
    if (snapshot.Quarantine is not null) {
      byte[] value = Convert.FromBase64String(snapshot.Quarantine);
      if (fsetxattr(stage, quarantine, value, (nuint)value.Length, 0, 0) != 0)
        throw Failure("Cannot preserve the quarantine attribute");
    }
    var restored = Inspect(stage);
    snapshot.CheckStage(restored);
    if (snapshot.Mode != restored.Mode || snapshot.Quarantine != restored.Quarantine)
      throw new IOException("The target's permissions or quarantine attribute cannot be preserved.");
  }

  internal static void Publish(string stage, string path, bool replace) {
    const uint renameExclusive = 4;
    if (renamex_np(stage, path, replace ? 0u : renameExclusive) != 0)
      throw Failure("Cannot publish the staged file");
  }

  private static IOException Failure(string action, int? error = null) =>
      new($"{action}: {new Win32Exception(error ?? Marshal.GetLastPInvokeError()).Message}");

  [StructLayout(LayoutKind.Explicit, Size = 144)]
  private struct DarwinStat {
    [FieldOffset(0)] internal uint Device;
    [FieldOffset(4)] internal ushort Mode;
    [FieldOffset(6)] internal ushort Links;
    [FieldOffset(8)] internal ulong Inode;
    [FieldOffset(16)] internal uint Owner;
    [FieldOffset(20)] internal uint Group;
    [FieldOffset(64)] internal long ChangeSeconds;
    [FieldOffset(72)] internal long ChangeNanoseconds;
    [FieldOffset(116)] internal uint Flags;
  }

  [DllImport("libc", SetLastError = true, BestFitMapping = false, ThrowOnUnmappableChar = true)]
  private static extern int lstat([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out DarwinStat info);

  [DllImport("libc", EntryPoint = "lstat$INODE64", SetLastError = true, BestFitMapping = false, ThrowOnUnmappableChar = true)]
  private static extern int LStatIntel([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out DarwinStat info);

  [DllImport("libc", SetLastError = true)]
  private static extern int fstat(SafeFileHandle handle, out DarwinStat info);

  [DllImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)]
  private static extern int FStatIntel(SafeFileHandle handle, out DarwinStat info);

  [DllImport("libc", SetLastError = true, BestFitMapping = false, ThrowOnUnmappableChar = true)]
  private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

  [DllImport("libc", SetLastError = true)]
  private static extern IntPtr acl_get_fd(SafeFileHandle handle);

  [DllImport("libc")]
  private static extern int acl_free(IntPtr acl);

  [DllImport("libc", SetLastError = true)]
  private static extern nint flistxattr(SafeFileHandle handle, [Out] byte[] names, nuint size, int options);

  [DllImport("libc", SetLastError = true, BestFitMapping = false, ThrowOnUnmappableChar = true)]
  private static extern nint fgetxattr(SafeFileHandle handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
      [Out] byte[] value, nuint size, uint position, int options);

  [DllImport("libc", SetLastError = true, BestFitMapping = false, ThrowOnUnmappableChar = true)]
  private static extern int fsetxattr(SafeFileHandle handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
      byte[] value, nuint size, uint position, int options);

  [DllImport("libc", SetLastError = true, BestFitMapping = false, ThrowOnUnmappableChar = true)]
  private static extern int renamex_np([MarshalAs(UnmanagedType.LPUTF8Str)] string source,
      [MarshalAs(UnmanagedType.LPUTF8Str)] string target, uint flags);
}
