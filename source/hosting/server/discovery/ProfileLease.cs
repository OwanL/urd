namespace Urd.Server;

internal static class ProfileLease {
  // FileStream reports ERROR_SHARING_VIOLATION on Windows and EWOULDBLOCK on Unix.
  internal static bool IsBusy(IOException error) {
    if (OperatingSystem.IsWindows())
      return (error.HResult & 0xffff) == 32;
    return error.HResult == (OperatingSystem.IsMacOS() ? 35 : 11);
  }

  internal static FileStream Acquire(string path) {
    if (OperatingSystem.IsMacOS() && DarwinProfileLease.TryAcquire(path) is { } lease)
      return lease;
    return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
  }
}
