namespace Urd.Server;

// Observe the original lock before dispatch; hold its exclusive release through both stop checks.
internal sealed class ProfileLease : IDisposable {
  private readonly string path;
  private readonly string? identity;
  private FileStream? file;

  internal static FileStream Acquire(string path) {
    if (OperatingSystem.IsMacOS() && DarwinProfileLease.TryAcquire(path) is { } lease)
      return lease;
    return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
  }

  internal ProfileLease(string path) {
    this.path = path;
    if (OperatingSystem.IsWindows())
      identity = WindowsProfileLease.FileIdentity(path);
    else
      file = UnixCommandFiles.OpenRegularFile(path);
  }

  internal bool TakeReleased() {
    if (OperatingSystem.IsWindows())
      return WindowsProfileLease.Released(path, identity!, out file);
    return OperatingSystem.IsMacOS() ? UnixCommandFiles.TakeReleasedLease(file!, path)
        : LinuxProfileLease.TakeReleasedLease(file!, path);
  }

  public void Dispose() => file?.Dispose();
}
