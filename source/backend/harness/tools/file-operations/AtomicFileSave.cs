using System.Runtime.Versioning;

namespace Urd.Core.Tools;

// Prepares a private version, then publishes it in one non-cancellable filesystem operation.
internal static class AtomicFileSave {
  internal static async Task SaveAsync(string path, bool create,
      Func<Stream?, Stream, CancellationToken, Task> prepare, CancellationToken cancellation) {
    cancellation.ThrowIfCancellationRequested();
    if (OperatingSystem.IsWindowsVersionAtLeast(10)) {
      AtomicSaveWindows.ValidatePath(path);
      PrepareDirectory(path, create);
      await AtomicSaveWindows.SaveAsync(path, create, prepare, cancellation).ConfigureAwait(false);
    } else if (OperatingSystem.IsLinux()) {
      string directory = PrepareDirectory(path, create);
      await SaveLinuxAsync(path, directory, create, prepare, cancellation).ConfigureAwait(false);
    } else {
      throw new PlatformNotSupportedException("Atomic file saves are not supported on this platform.");
    }
  }

  private static string PrepareDirectory(string path, bool create) {
    string directory = Path.GetDirectoryName(path) ?? throw new IOException("The target must be a file.");
    if (create)
      Directory.CreateDirectory(directory);
    return directory;
  }

  [UnsupportedOSPlatform("windows")]
  private static async Task SaveLinuxAsync(string path, string directory, bool create,
      Func<Stream?, Stream, CancellationToken, Task> prepare, CancellationToken cancellation) {
    string stagingName = Path.Combine(directory, $".urd-save-{Guid.NewGuid():N}.tmp");
    string stagePath = Path.Combine(stagingName, "file");
    bool ownsStage = false;
    bool ownsStagingDirectory = false;
    bool published = false;
    try {
      using var original = OpenOriginal(path);
      var snapshot = original is null ? null : AtomicSaveLinux.Inspect(original.SafeFileHandle);
      if (snapshot is null && !create)
        throw new FileNotFoundException("The file to edit does not exist.", path);
      AtomicSaveLinux.CreateStagingDirectory(stagingName);
      ownsStagingDirectory = true;
      await using var stage = new FileStream(stagePath, FileMode.CreateNew, FileAccess.ReadWrite,
          FileShare.None, 4096, FileOptions.Asynchronous);
      ownsStage = true;
      if (snapshot is not null)
        snapshot.CheckStage(AtomicSaveLinux.Inspect(stage.SafeFileHandle));
      await prepare(original, stage, cancellation).ConfigureAwait(false);
      await stage.FlushAsync(cancellation).ConfigureAwait(false);
      if (snapshot is not null)
        File.SetUnixFileMode(stage.SafeFileHandle, snapshot.Mode);
      if (original is not null)
        await original.DisposeAsync().ConfigureAwait(false);

      CheckTarget(path, snapshot);
      cancellation.ThrowIfCancellationRequested();
      AtomicSaveLinux.Publish(stagePath, path, replace: snapshot is not null);
      published = true;
    } finally {
      if (ownsStage && !published)
        File.Delete(stagePath);
      if (ownsStagingDirectory)
        RemoveStagingDirectory(stagingName, published);
    }
  }

  private static void CheckTarget(string path, FileSaveState? snapshot) {
    // Refuse an observed outside change. There is no general path-identity lock between this
    // check and rename. A newly created path is protected by no-replace rename instead.
    if (snapshot is null)
      return;
    using var current = OpenOriginal(path);
    if (current is null || !snapshot.Matches(AtomicSaveLinux.Inspect(current.SafeFileHandle)))
      throw new IOException("The target changed while the save was being prepared.");
  }

  private static FileStream? OpenOriginal(string path) {
    var handle = AtomicSaveLinux.OpenOriginal(path);
    if (handle is null)
      return null;
    try {
      return new FileStream(handle, FileAccess.Read);
    } catch {
      handle.Dispose();
      throw;
    }
  }

  private static void RemoveStagingDirectory(string path, bool published) {
    try {
      Directory.Delete(path);
    } catch (Exception failure) when (published && failure is IOException or UnauthorizedAccessException) {
      // The now-empty directory could not be reclaimed; the rename still succeeded.
    }
  }
}
