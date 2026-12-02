using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Urd.Core.Tools;

// Writes the existing NTFS file's unnamed stream in a transaction, without replacing its identity.
internal static class AtomicSaveWindows {
  private const uint genericRead = 0x80000000;
  private const uint genericWrite = 0x40000000;
  private const uint openReparsePoint = 0x00200000;
  private const uint supportsTransactions = 0x00200000;
  private const uint doNotPromote = 1;
  private const int transactionAlreadyAborted = 6704;

  internal static void ValidatePath(string path) {
    if (path.Length < 4 || path[1] != ':' || path[2] != '\\' || !char.IsAsciiLetter(path[0])
        || path.AsSpan(2).Contains(':'))
      throw new IOException("Transactional saves require an ordinary Windows drive path without a named stream.");
  }

  internal static async Task SaveAsync(string path, bool create,
      Func<Stream?, Stream, CancellationToken, Task> prepare, CancellationToken cancellation) {
    try {
      using var transaction = CreateTransaction(IntPtr.Zero, IntPtr.Zero, doNotPromote, 0, 0, 0, IntPtr.Zero);
      if (transaction.IsInvalid)
        throw Failure("Cannot start a transactional NTFS save");
      try {
        await StageAsync($@"\\?\{path}", transaction, create, prepare, cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
      } catch {
        if (!RollbackTransaction(transaction) && Marshal.GetLastPInvokeError() != transactionAlreadyAborted)
          throw Failure("Cannot confirm rollback of the transactional file save");
        throw;
      }
      if (!CommitTransaction(transaction))
        throw Failure("Cannot commit the transactional file save");
    } catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) {
      throw new PlatformNotSupportedException("Transactional NTFS saves are not available on this version of Windows.", error);
    }
  }

  private static async Task StageAsync(string path, SafeFileHandle transaction, bool create,
      Func<Stream?, Stream, CancellationToken, Task> prepare, CancellationToken cancellation) {
    using var target = OpenTarget(path, transaction, create, out bool existing);
    CheckVolume(target);
    var info = Inspect(target);
    const FileAttributes ordinary = FileAttributes.Archive | FileAttributes.Normal | FileAttributes.Hidden;
    if (info.Links != 1 || (info.Attributes & ~ordinary) != 0)
      throw new IOException("Transactional saves require an ordinary writable file with one hard link.");

    await using var stage = new FileStream(target, FileAccess.ReadWrite);
    stage.SetLength(0); // The first mutation pins the file's directory ancestry until settlement.
    // An independent read-only handle sees the committed bytes. Verify it resolves to the locked file.
    using var original = existing ? OpenSnapshot(path, info) : null;
    await prepare(original, stage, cancellation).ConfigureAwait(false);
    await stage.FlushAsync(cancellation).ConfigureAwait(false);
  }

  private static SafeFileHandle OpenTarget(string path, SafeFileHandle transaction, bool create, out bool existing) {
    existing = true;
    var handle = OpenTransacted(path, FileMode.Open, transaction);
    if (!handle.IsInvalid)
      return handle;
    int error = Marshal.GetLastPInvokeError();
    handle.Dispose();
    if (error is not (2 or 3)) // File or parent not found.
      throw Failure("Cannot open the target for a transactional NTFS save", error);
    if (!create)
      throw new FileNotFoundException("The file to edit does not exist.");

    // An outside creator between the two opens wins. Never fall back to opening its file.
    existing = false;
    handle = OpenTransacted(path, FileMode.CreateNew, transaction);
    if (!handle.IsInvalid)
      return handle;
    error = Marshal.GetLastPInvokeError();
    handle.Dispose();
    throw Failure("Cannot create the target for a transactional NTFS save", error);
  }

  private static SafeFileHandle OpenTransacted(string path, FileMode mode, SafeFileHandle transaction) =>
    CreateFileTransacted(path, genericRead | genericWrite, FileShare.Read, IntPtr.Zero, mode, openReparsePoint,
        IntPtr.Zero, transaction, IntPtr.Zero, IntPtr.Zero);

  private static FileStream OpenSnapshot(string path, WindowsFileInformation target) {
    var handle = CreateFile(path, genericRead, FileShare.ReadWrite, IntPtr.Zero, FileMode.Open, openReparsePoint, IntPtr.Zero);
    try {
      if (handle.IsInvalid)
        throw Failure("Cannot read the committed contents of the save target");
      var info = Inspect(handle);
      if (info.Volume != target.Volume || info.IndexHigh != target.IndexHigh || info.IndexLow != target.IndexLow)
        throw new IOException("The target changed while the save was being prepared.");
      return new FileStream(handle, FileAccess.Read);
    } catch {
      handle.Dispose();
      throw;
    }
  }

  private static void CheckVolume(SafeFileHandle handle) {
    // Check the opened file's volume, not the drive letter, which may conceal a mount or share.
    var fileSystem = new char[16];
    if (!GetVolumeInformationByHandle(handle, IntPtr.Zero, 0, out _, out _, out uint flags, fileSystem, (uint)fileSystem.Length))
      throw Failure("Cannot inspect the transactional save volume");
    if ((flags & supportsTransactions) == 0 || !fileSystem.AsSpan(0, 5).SequenceEqual("NTFS\0"))
      throw new IOException("Transactional saves require a local NTFS volume with transactions enabled.");
  }

  private static WindowsFileInformation Inspect(SafeFileHandle handle) =>
    GetFileInformationByHandle(handle, out WindowsFileInformation info)
      ? info : throw Failure("Cannot inspect the transactional save file");

  private static IOException Failure(string action, int? error = null) {
    var native = new Win32Exception(error ?? Marshal.GetLastPInvokeError());
    return new IOException($"{action}: {native.Message}", native);
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct WindowsFileInformation {
    internal FileAttributes Attributes;
    internal uint CreationLow, CreationHigh, LastAccessLow, LastAccessHigh, LastWriteLow, LastWriteHigh;
    internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
  }

  [DllImport("ktmw32.dll", SetLastError = true)]
  private static extern SafeFileHandle CreateTransaction(IntPtr attributes, IntPtr unitOfWork, uint options,
      uint isolationLevel, uint isolationFlags, uint timeout, IntPtr description);

  [DllImport("ktmw32.dll", SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool CommitTransaction(SafeFileHandle transaction);

  [DllImport("ktmw32.dll", SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool RollbackTransaction(SafeFileHandle transaction);

  [DllImport("kernel32.dll", EntryPoint = "CreateFileTransactedW", CharSet = CharSet.Unicode, SetLastError = true)]
  private static extern SafeFileHandle CreateFileTransacted(string path, uint access, FileShare share, IntPtr attributes,
      FileMode disposition, uint flags, IntPtr template, SafeFileHandle transaction, IntPtr miniVersion, IntPtr extendedParameter);

  [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
  private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr attributes,
      FileMode disposition, uint flags, IntPtr template);

  [DllImport("kernel32.dll", EntryPoint = "GetVolumeInformationByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool GetVolumeInformationByHandle(SafeFileHandle file, IntPtr volumeName, uint volumeNameLength,
      out uint serialNumber, out uint maxComponentLength, out uint flags, [Out] char[] fileSystemName, uint fileSystemNameLength);

  [DllImport("kernel32.dll", SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out WindowsFileInformation info);
}
