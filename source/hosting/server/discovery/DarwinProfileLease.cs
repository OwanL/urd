using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Urd.Server;

// Darwin flock reports no owner. A process-confined open-file-description lock conflicts
// with flock, survives unrelated opens/closes and lets F_GETLK report the actual owner.
internal static class DarwinProfileLease {
  private const short ReadLock = 1, WriteLock = 3;

  internal static FileStream? TryAcquire(string path) {
    if (RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
      return null;
    const int readWrite = 2, create = 0x200, noFollow = 0x100, closeOnExec = 0x1000000, closeOnFork = 0x08000000;
    const int setConfined = 95, setOfdLock = 90;
    var handle = new SafeFileHandle(open(path, readWrite | create | noFollow | closeOnExec | closeOnFork,
        0, 0, 0, 0, 0, 0, 0x180), ownsHandle: true); // 0600
    var request = new RecordLock { Type = WriteLock };
    if (!handle.IsInvalid && Confine(handle, setConfined, 0, 0, 0, 0, 0, 0, 1) == 0 &&
        Lock(handle, setOfdLock, 0, 0, 0, 0, 0, 0, ref request) == 0)
      return new FileStream(handle, FileAccess.ReadWrite);
    handle.Dispose();
    // Unsupported Darwin/filesystem: retain normal exclusive startup, but never accept a PID-less lock as proof.
    return null;
  }

  internal static bool Owns(string root, int pid, bool hostLease) {
    if (RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
      return false;
    const int getLock = 7;
    string path = Path.Combine(root, hostLease ? "urd-host.lock" : "urd.lock");
    using var file = UnixCommandFiles.OpenRegularFile(path);
    var request = new RecordLock { Type = ReadLock };
    return Lock(file.SafeFileHandle, getLock, 0, 0, 0, 0, 0, 0, ref request) == 0 &&
        request is { Type: WriteLock, Start: 0, Length: 0 } && request.Owner == pid && UnixCommandFiles.StillNamed(file, path);
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct RecordLock {
    internal long Start, Length;
    internal int Owner;
    internal short Type, Whence;
  }

  // Darwin arm64 variadic arguments start on the stack; occupy registers x2–x7 first.
  [DllImport("libc", BestFitMapping = false, ThrowOnUnmappableChar = true)]
  private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags,
      nint x2, nint x3, nint x4, nint x5, nint x6, nint x7, nint mode);

  [DllImport("libc", EntryPoint = "fcntl")]
  private static extern int Confine(SafeFileHandle file, int operation,
      nint x2, nint x3, nint x4, nint x5, nint x6, nint x7, nint value);

  [DllImport("libc", EntryPoint = "fcntl")]
  private static extern int Lock(SafeFileHandle file, int operation,
      nint x2, nint x3, nint x4, nint x5, nint x6, nint x7, ref RecordLock request);
}
