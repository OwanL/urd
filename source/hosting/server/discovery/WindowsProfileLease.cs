using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Urd.Server;

[SupportedOSPlatform("windows")]
internal static class WindowsProfileLease {
  private const uint ProcessDuplicateHandle = 0x0040;
  private const uint DuplicateSameAccess = 0x0002;
  private const uint GenericRead = 0x80000000;
  private const uint GenericWrite = 0x40000000;
  private const uint FileReadData = 0x0001;
  private const uint FileWriteData = 0x0002;
  private const uint FileReadAttributes = 0x0080;
  private const uint Delete = 0x00010000;
  private const uint ReadControl = 0x00020000;
  private const uint ShareAll = (uint)(FileShare.Read | FileShare.Write | FileShare.Delete);
  private const uint OpenExisting = 3;
  private const uint OpenReparsePoint = 0x00200000;
  private const uint BackupSemantics = 0x02000000;
  private const uint AttributeDirectory = 0x00000010;
  private const uint AttributeReparsePoint = 0x00000400;
  private const uint AttributeDevice = 0x00000040;
  private const int FileObject = 1;
  private const int OwnerSecurityInformation = 1;
  private const int SharingViolation = 32;

  internal static string Identity(string root) {
    using var directory = Open(root, FileReadAttributes | ReadControl, ShareAll, OpenReparsePoint | BackupSemantics);
    var info = Inspect(directory);
    if (!IsDirectory(info) || !OwnedByCurrentUser(directory))
      throw new IOException("The profile directory is not an owned directory.");
    return Identity(info);
  }

  internal static bool Owns(string root, int pid, int descriptor, bool hostLease) {
    uint remoteHandle = unchecked((uint)descriptor);
    if (pid <= 0 || remoteHandle is 0 or uint.MaxValue)
      return false;

    try {
      string directory = Identity(root);
      string path = Path.Combine(root, hostLease ? "urd-host.lock" : "urd.lock");
      using var process = OpenProcess(ProcessDuplicateHandle, false, (uint)pid);
      if (process.IsInvalid || !DuplicateHandle(process, (nint)(nuint)remoteHandle, GetCurrentProcess(),
          out nint localHandle, 0, false, DuplicateSameAccess))
        return false;

      using var lease = new SafeFileHandle(localHandle, ownsHandle: true);
      // Never ask DuplicateHandle for extra rights. Only a handle that was already open for
      // both reading and writing can be the owner, not a metadata-only handle beside it.
      const uint required = FileReadData | FileWriteData;
      if (NtQueryObject(lease, 0, out var basic, Marshal.SizeOf<ObjectInformation>(), out _) != 0 ||
          (basic.GrantedAccess & required) != required)
        return false;
      var held = Inspect(lease);
      if (!IsRegularFile(held) || !OwnedByCurrentUser(lease) || Identity(held) != FileIdentity(path) ||
          !HasExclusiveShare(path))
        return false;
      return Identity(root) == directory && FileIdentity(path) == Identity(held);
    } catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
        InvalidOperationException or System.Security.SecurityException or NotSupportedException or Win32Exception) {
      return false;
    }
  }

  // Zero desired access permits querying the current file identity while its exclusive lease is open.
  internal static string FileIdentity(string path) {
    using var file = Open(path, 0, ShareAll, OpenReparsePoint);
    var info = Inspect(file);
    if (!IsRegularFile(info))
      throw new IOException("The profile lock is not an ordinary file.");
    return Identity(info);
  }

  internal static FileStream OpenRegularFile(string path) {
    var handle = Open(path, GenericRead | ReadControl, ShareAll, OpenReparsePoint);
    try {
      var info = Inspect(handle);
      if (!IsRegularFile(info) || !OwnedByCurrentUser(handle))
        throw new IOException("The profile log is not an owned regular file.");
      return new FileStream(handle, FileAccess.Read);
    } catch {
      handle.Dispose();
      throw;
    }
  }

  internal static bool Released(string path, string identity, out FileStream? acquired) {
    acquired = null;
    SafeFileHandle? handle = null;
    try {
      handle = Open(path, GenericRead | GenericWrite | ReadControl, 0, OpenReparsePoint);
      var info = Inspect(handle);
      if (!IsRegularFile(info) || !OwnedByCurrentUser(handle) || Identity(info) != identity ||
          FileIdentity(path) != identity)
        return false;

      var stream = new FileStream(handle, FileAccess.ReadWrite);
      handle = null;
      acquired = stream;
      return true;
    } catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
        InvalidOperationException or System.Security.SecurityException or NotSupportedException or Win32Exception) {
      return false;
    } finally {
      handle?.Dispose();
    }
  }

  private static bool HasExclusiveShare(string path) =>
      BlocksSharedOpen(path, FileReadData) && BlocksSharedOpen(path, FileWriteData) && BlocksSharedOpen(path, Delete);

  private static bool BlocksSharedOpen(string path, uint access) {
    using var candidate = CreateFile(path, access, ShareAll, IntPtr.Zero, OpenExisting, OpenReparsePoint, IntPtr.Zero);
    return candidate.IsInvalid && Marshal.GetLastPInvokeError() == SharingViolation;
  }

  private static SafeFileHandle Open(string path, uint access, uint share, uint flags) {
    var handle = CreateFile(path, access, share, IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);
    if (!handle.IsInvalid)
      return handle;

    int error = Marshal.GetLastPInvokeError();
    handle.Dispose();
    var cause = new Win32Exception(error);
    if (error is 2 or 3)
      throw new FileNotFoundException("The profile file does not exist.", path, cause);
    if (error == 5)
      throw new UnauthorizedAccessException("The profile file could not be opened.", cause);
    throw new IOException("The profile file could not be opened.", cause);
  }

  private static FileInformation Inspect(SafeFileHandle handle) {
    if (!GetFileInformationByHandle(handle, out var info))
      throw Failure("Cannot inspect the profile file");
    return info;
  }

  private static bool IsDirectory(FileInformation info) =>
      (info.FileAttributes & AttributeDirectory) != 0 && (info.FileAttributes & (AttributeReparsePoint | AttributeDevice)) == 0;

  private static bool IsRegularFile(FileInformation info) =>
      (info.FileAttributes & (AttributeDirectory | AttributeReparsePoint | AttributeDevice)) == 0 && info.NumberOfLinks == 1;

  private static string Identity(FileInformation info) =>
      $"{info.VolumeSerial:x8}:{info.FileIndexHigh:x8}{info.FileIndexLow:x8}";

  private static bool OwnedByCurrentUser(SafeFileHandle handle) {
    if (GetSecurityInfo(handle, FileObject, OwnerSecurityInformation, out nint owner, out _, out _, out _,
        out nint descriptor) != 0 || owner == IntPtr.Zero || descriptor == IntPtr.Zero)
      return false;
    try {
      using var current = WindowsIdentity.GetCurrent();
      return current.User is { } user && new SecurityIdentifier(owner).Equals(user);
    } finally {
      _ = LocalFree(descriptor);
    }
  }

  private static IOException Failure(string action) {
    var native = new Win32Exception(Marshal.GetLastPInvokeError());
    return new IOException($"{action}: {native.Message}", native);
  }

  [StructLayout(LayoutKind.Explicit, Size = 56)] // PUBLIC_OBJECT_BASIC_INFORMATION
  private struct ObjectInformation {
    [FieldOffset(4)] internal uint GrantedAccess;
  }

  [DllImport("ntdll.dll")]
  private static extern int NtQueryObject(SafeFileHandle handle, int kind, out ObjectInformation info, int length, out int size);

  [StructLayout(LayoutKind.Sequential)]
  private struct FileInformation {
    internal uint FileAttributes;
    internal uint CreationLow, CreationHigh, LastAccessLow, LastAccessHigh, LastWriteLow, LastWriteHigh;
    internal uint VolumeSerial, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
  }

  [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
  private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr securityAttributes,
      uint creationDisposition, uint flags, IntPtr template);

  [DllImport("kernel32.dll", SetLastError = true)]
  private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle,
      uint processId);

  [DllImport("kernel32.dll")]
  private static extern nint GetCurrentProcess();

  [DllImport("kernel32.dll", SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool DuplicateHandle(SafeProcessHandle sourceProcess, nint sourceHandle, nint targetProcess,
      out nint targetHandle, uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint options);

  [DllImport("kernel32.dll", SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);

  [DllImport("advapi32.dll", SetLastError = true)]
  private static extern uint GetSecurityInfo(SafeFileHandle handle, int objectType, int securityInformation,
      out nint owner, out nint group, out nint dacl, out nint sacl, out nint securityDescriptor);

  [DllImport("kernel32.dll")]
  private static extern nint LocalFree(nint memory);
}
