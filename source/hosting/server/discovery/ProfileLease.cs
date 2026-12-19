namespace Urd.Server;

internal static class ProfileLease {
  internal static FileStream Acquire(string path) {
    if (OperatingSystem.IsMacOS() && DarwinProfileLease.TryAcquire(path) is { } lease)
      return lease;
    return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
  }
}
