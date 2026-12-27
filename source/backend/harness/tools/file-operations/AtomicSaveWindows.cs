using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Storage.FileSystem;
using static Windows.Win32.Foundation.GENERIC_ACCESS_RIGHTS;
using static Windows.Win32.Storage.FileSystem.FILE_SHARE_MODE;

namespace Urd.Core.Tools;

// Writes the existing NTFS file's unnamed stream in a transaction, without replacing its identity.
[SupportedOSPlatform("windows10.0")]
internal static class AtomicSaveWindows {
  private const int transactionAlreadyAborted = 6704;

  internal static void ValidatePath(string path) {
    if (path.Length < 4 || path[1] != ':' || path[2] != '\\' || !char.IsAsciiLetter(path[0])
        || path.AsSpan(2).Contains(':'))
      throw new IOException("Transactional saves require an ordinary Windows drive path without a named stream.");
  }

  internal static async Task SaveAsync(string path, bool create,
      Func<Stream?, Stream, CancellationToken, Task> prepare, CancellationToken cancellation) {
    try {
      using var transaction = PInvoke.CreateTransaction(CreateOptions: PInvoke.TRANSACTION_DO_NOT_PROMOTE);
      if (transaction.IsInvalid)
        throw Failure("Cannot start a transactional NTFS save");
      try {
        await StageAsync($@"\\?\{path}", transaction, create, prepare, cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
      } catch {
        if (!PInvoke.RollbackTransaction(transaction) && Marshal.GetLastPInvokeError() != transactionAlreadyAborted)
          throw Failure("Cannot confirm rollback of the transactional file save");
        throw;
      }
      if (!PInvoke.CommitTransaction(transaction))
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
    if (info.nNumberOfLinks != 1 || ((FileAttributes)info.dwFileAttributes & ~ordinary) != 0)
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
    var handle = OpenTransacted(path, FILE_CREATION_DISPOSITION.OPEN_EXISTING, transaction);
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
    handle = OpenTransacted(path, FILE_CREATION_DISPOSITION.CREATE_NEW, transaction);
    if (!handle.IsInvalid)
      return handle;
    error = Marshal.GetLastPInvokeError();
    handle.Dispose();
    throw Failure("Cannot create the target for a transactional NTFS save", error);
  }

  private static SafeFileHandle OpenTransacted(string path, FILE_CREATION_DISPOSITION mode, SafeFileHandle transaction) =>
    PInvoke.CreateFileTransacted(path, (uint)(GENERIC_READ | GENERIC_WRITE), FILE_SHARE_READ, null, mode,
        FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT, null, transaction);

  private static FileStream OpenSnapshot(string path, BY_HANDLE_FILE_INFORMATION target) {
    var handle = PInvoke.CreateFile(path, (uint)GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, null,
        FILE_CREATION_DISPOSITION.OPEN_EXISTING, FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT, null);
    try {
      if (handle.IsInvalid)
        throw Failure("Cannot read the committed contents of the save target");
      var info = Inspect(handle);
      if (info.dwVolumeSerialNumber != target.dwVolumeSerialNumber
          || info.nFileIndexHigh != target.nFileIndexHigh || info.nFileIndexLow != target.nFileIndexLow)
        throw new IOException("The target changed while the save was being prepared.");
      return new FileStream(handle, FileAccess.Read);
    } catch {
      handle.Dispose();
      throw;
    }
  }

  private static void CheckVolume(SafeFileHandle handle) {
    // Check the opened file's volume, not the drive letter, which may conceal a mount or share.
    Span<char> fileSystem = stackalloc char[16];
    if (!PInvoke.GetVolumeInformationByHandle(handle, default, out _, out _, out uint flags, fileSystem))
      throw Failure("Cannot inspect the transactional save volume");
    if ((flags & PInvoke.FILE_SUPPORTS_TRANSACTIONS) == 0 || !fileSystem[..5].SequenceEqual("NTFS\0"))
      throw new IOException("Transactional saves require a local NTFS volume with transactions enabled.");
  }

  private static BY_HANDLE_FILE_INFORMATION Inspect(SafeFileHandle handle) =>
    PInvoke.GetFileInformationByHandle(handle, out var info)
      ? info : throw Failure("Cannot inspect the transactional save file");

  private static IOException Failure(string action, int? error = null) {
    var native = new Win32Exception(error ?? Marshal.GetLastPInvokeError());
    return new IOException($"{action}: {native.Message}", native);
  }
}
