using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Urd.Server;

internal static class LinuxProfileLease {
  private const int SocketLevel = 1, PeerCredentials = 17, PeerPidFd = 77;
  private const int CurrentDirectory = -100, NoFollow = 0x100;
  private const int DirectoryMode = 0x4000, RegularFileMode = 0x8000;
  private const uint IdentityFields = 0x10f; // statx: type, mode, links, UID and inode

  // An abstract address has no filesystem entry or stale socket to unlink. Aliases resolve to one name.
  internal static UnixDomainSocketEndPoint Endpoint(string root) {
    if (!Owned(root, DirectoryMode, out var directory))
      throw new IOException("Cannot verify the profile directory.");
    return new UnixDomainSocketEndPoint($"\0urd.{directory.Owner:x}.{directory.DeviceMajor:x}.{directory.DeviceMinor:x}.{directory.Inode:x}");
  }

  internal static bool SameDirectory(string root, string other) => root == other ||
      Owned(root, DirectoryMode, out var selected) && Owned(other, DirectoryMode, out var inherited) &&
      selected.DeviceMajor == inherited.DeviceMajor && selected.DeviceMinor == inherited.DeviceMinor && selected.Inode == inherited.Inode;

  internal static bool SameUser(Socket connection) => Peer(connection) > 0;

  internal static int Peer(Socket connection) {
    Span<byte> credentials = stackalloc byte[12]; // Linux ucred: pid, uid, gid
    return connection.GetRawSocketOption(SocketLevel, PeerCredentials, credentials) == credentials.Length &&
        BitConverter.ToUInt32(credentials[4..]) == geteuid() ? BitConverter.ToInt32(credentials) : 0;
  }

  internal static bool Verify(Socket connection, string root, int leaseFd, bool hostLease = false) {
    try {
      return VerifyPeer(connection, root, leaseFd, hostLease);
    } catch (Exception error) when (error is SocketException or IOException or UnauthorizedAccessException) {
      // Missing SO_PEERPIDFD, inaccessible procfs or a disappearing peer is not proof.
      return false;
    }
  }

  private static bool VerifyPeer(Socket connection, string root, int leaseFd, bool hostLease) {
    int pid = Peer(connection);
    if (pid <= 0 || leaseFd < 0)
      return false;

    // Get the original peer's pidfd from the socket, never by reopening a reusable PID.
    Span<byte> bytes = stackalloc byte[sizeof(int)];
    if (connection.GetRawSocketOption(SocketLevel, PeerPidFd, bytes) != bytes.Length)
      return false;
    int fd = BitConverter.ToInt32(bytes);
    using var peer = new SafeFileHandle(fd, ownsHandle: true);
    string path = Path.Combine(root, hostLease ? "urd-host.lock" : "urd.lock");
    if (peer.IsInvalid || !Owned(root, DirectoryMode, out _) || !Owned(path, RegularFileMode, out var lease))
      return false;

    var watch = new PollDescriptor { Descriptor = fd, Events = 1 }; // POLLIN on exit
    return HoldsLock(pid, leaseFd, lease) && Owned(path, RegularFileMode, out var current) &&
        current.DeviceMajor == lease.DeviceMajor && current.DeviceMinor == lease.DeviceMinor &&
        current.Inode == lease.Inode && poll(ref watch, 1, 0) == 0;
  }

  internal static bool TakeReleasedLease(FileStream file, string path) {
    const int exclusiveNonBlocking = 2 | 4, emptyPath = 0x1000;
    if (flock(file.SafeFileHandle, exclusiveNonBlocking) != 0 || !Owned(path, RegularFileMode, out var current))
      return false;
#pragma warning disable S3869 // FileStream owns the open handle throughout the verification.
    int descriptor = (int)file.SafeFileHandle.DangerousGetHandle();
#pragma warning restore S3869
    return StatPath(descriptor, "", emptyPath, IdentityFields, out var held) == 0 &&
        current.DeviceMajor == held.DeviceMajor && current.DeviceMinor == held.DeviceMinor && current.Inode == held.Inode;
  }

  [DllImport("libc")]
  private static extern int flock(SafeFileHandle file, int operation);

  // Open without following a swapped symlink or waiting on a FIFO. Check the handle, not the pathname.
  internal static FileStream OpenRegularFile(string path) {
    const int nonBlocking = 0x800, noFollow = 0x20000, closeOnExec = 0x80000, emptyPath = 0x1000;
    int fd = Open(path, nonBlocking | noFollow | closeOnExec);
    if (fd < 0) {
      if (Marshal.GetLastPInvokeError() == 2)
        throw new FileNotFoundException();
      throw new IOException();
    }
    var handle = new SafeFileHandle(fd, ownsHandle: true);
    try {
      if (StatPath(fd, "", emptyPath, IdentityFields, out var info) != 0 || !Matches(info, RegularFileMode, geteuid()))
        throw new IOException();
      return new FileStream(handle, FileAccess.Read);
    } catch {
      handle.Dispose();
      throw;
    }
  }

  [DllImport("libc", EntryPoint = "open", SetLastError = true, BestFitMapping = false, ThrowOnUnmappableChar = true)]
  private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

  internal static bool OwnedPath(string path, bool directory) =>
      Owned(path, directory ? DirectoryMode : RegularFileMode, out var info) && (info.Mode & 0x12) == 0;

  // Serialize setup and removal across masters without leaving a lock file behind.
  internal static SafeFileHandle LockDirectory(string path) {
    const int directory = 0x10000, noFollow = 0x20000, closeOnExec = 0x80000;
    var handle = new SafeFileHandle(Open(path, directory | noFollow | closeOnExec), ownsHandle: true);
    const int exclusive = 2, nonBlocking = 4;
    if (!handle.IsInvalid && flock(handle, exclusive | nonBlocking) == 0)
      return handle;
    handle.Dispose();
    throw new IOException();
  }

  private static bool Owned(string path, int type, out LinuxStat info) =>
      StatPath(CurrentDirectory, path, NoFollow, IdentityFields, out info) == 0 && Matches(info, type, geteuid());

  private static bool Matches(LinuxStat info, int type, uint owner) =>
      (info.Mask & IdentityFields) == IdentityFields && info.Owner == owner &&
      (info.Mode & 0xf000) == type && (type == DirectoryMode || info.Links == 1);

  internal static bool OwnsProfile(string root, int pid, int leaseFd) =>
      Owned(Path.Combine(root, "urd.lock"), RegularFileMode, out var lease) && HoldsLock(pid, leaseFd, lease);

  private static bool HoldsLock(int pid, int leaseFd, LinuxStat lease) {
    // Inspect just the hinted descriptor, without opening or competing for urd.lock.
    using var info = File.Open($"/proc/{pid}/fdinfo/{leaseFd}", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
    Span<byte> buffer = stackalloc byte[4096];
    int size = info.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
    if (size == buffer.Length)
      return false;

    string device = $"{lease.DeviceMajor:x2}:{lease.DeviceMinor:x2}:{lease.Inode}";
    string expected = $"lock: 1: FLOCK ADVISORY WRITE {pid} {device} 0 EOF";
    return Encoding.ASCII.GetString(buffer[..size]).Split('\n').Any(line =>
        string.Join(' ', line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) == expected);
  }

  [StructLayout(LayoutKind.Explicit, Size = 256)]
  private struct LinuxStat {
    [FieldOffset(0)] internal uint Mask;
    [FieldOffset(16)] internal uint Links;
    [FieldOffset(20)] internal uint Owner;
    [FieldOffset(28)] internal ushort Mode;
    [FieldOffset(32)] internal ulong Inode;
    [FieldOffset(136)] internal uint DeviceMajor;
    [FieldOffset(140)] internal uint DeviceMinor;
  }

  [StructLayout(LayoutKind.Explicit, Size = 8)]
  private struct PollDescriptor {
    [FieldOffset(0)] internal int Descriptor;
    [FieldOffset(4)] internal short Events;
  }

  [DllImport("libc", EntryPoint = "statx", BestFitMapping = false, ThrowOnUnmappableChar = true)]
  private static extern int StatPath(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
      int flags, uint mask, out LinuxStat info);

  [DllImport("libc")]
  private static extern uint geteuid();

  [DllImport("libc")]
  private static extern int poll(ref PollDescriptor descriptor, nuint count, int timeout);
}
