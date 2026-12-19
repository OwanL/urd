using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Urd.Server;

internal static class BuildHostRestore {
  internal const string CookieFileName = "playwright-profile.cookies.json";
  private const UnixFileMode OwnerOnlyFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
  private const UnixFileMode OwnerOnlyDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

  internal static string DatabaseBackupPath(string dataRoot, string attemptId) {
    if (!Guid.TryParseExact(attemptId, "N", out Guid id) || id.ToString("N") != attemptId)
      throw new InvalidOperationException("Build trial has an invalid attempt ID.");
    return Path.Combine(Path.GetFullPath(dataRoot), "host-backups", attemptId + ".sqlite");
  }

  internal static string CookieBackupPath(string dbBackupPath) => Path.ChangeExtension(dbBackupPath, ".cookies.json");

  internal static string EnsureBackupDirectory(string dataRoot, string attemptId) {
    string backupPath = DatabaseBackupPath(dataRoot, attemptId);
    string directory = Path.GetDirectoryName(backupPath)!;
    if (!Directory.Exists(directory)) {
      if (OperatingSystem.IsWindows())
        Directory.CreateDirectory(directory);
      else
        Directory.CreateDirectory(directory, OwnerOnlyDirectory);
    }
    CheckBackupDirectory(directory);
    using FileStream? existing = OpenOptionalRegularFile(backupPath);
    if (existing is not null)
      throw new IOException("Build backup already exists.");
    return backupPath;
  }

  // The caller holds the profile lease after server drain.
  internal static BuildCookieBackup CaptureCookies(string dataRoot, BuildTrialState trial) {
    string dbBackupPath = ValidateBackupPaths(dataRoot, trial);
    CheckBackupDirectory(Path.GetDirectoryName(dbBackupPath)!);
    using var databaseBackup = HostRecovery.OpenRegularFile(dbBackupPath);
    CheckDatabaseHeader(databaseBackup);
    string cookieBackupPath = CookieBackupPath(dbBackupPath);
    using FileStream? existing = OpenOptionalRegularFile(cookieBackupPath);
    if (existing is not null)
      throw new IOException("Cookie backup already exists.");

    string sourcePath = Path.Combine(dataRoot, CookieFileName);
    using FileStream? source = OpenOptionalRegularFile(sourcePath);
    if (source is null)
      return new BuildCookieBackup(false, null);
    CopyStreamAtomic(source, cookieBackupPath, ".tmp-");
    return new BuildCookieBackup(true, cookieBackupPath);
  }

  // The caller holds the profile lease until the restored state is committed.
  internal static void Profile(string dataRoot, BuildTrialState trial) {
    string dbBackupPath = ValidateBackupPaths(dataRoot, trial);
    CheckBackupDirectory(Path.GetDirectoryName(dbBackupPath)!);
    using var databaseBackup = HostRecovery.OpenRegularFile(dbBackupPath);
    CheckDatabaseHeader(databaseBackup);
    using FileStream? cookieBackup = trial.CookieBackup is { Existed: true }
        ? HostRecovery.OpenRegularFile(trial.CookieBackup.BackupPath!) : null;

    Database(dataRoot, databaseBackup);
    Cookies(dataRoot, trial.CookieBackup, cookieBackup);
  }

  private static void CheckDatabaseHeader(FileStream backup) {
    // SQLite's backup API writes a complete standalone database. Even a truncated
    // snapshot can have an intact first page, so check the recorded page count too.
    Span<byte> header = stackalloc byte[32];
    backup.ReadExactly(header);
    int pageSize = BinaryPrimitives.ReadUInt16BigEndian(header[16..]);
    if (pageSize == 1)
      pageSize = 65536;
    uint pages = BinaryPrimitives.ReadUInt32BigEndian(header[28..]);
    if (!header[..16].SequenceEqual("SQLite format 3\0"u8) || pageSize < 512 || !BitOperations.IsPow2(pageSize) ||
        pages == 0 || backup.Length != (long)pageSize * pages)
      throw new IOException("Invalid or incomplete database backup.");
    backup.Position = 0;
  }

  private static void Database(string dataRoot, Stream backup) {
    string database = Path.Combine(dataRoot, "urd.sqlite");
    string temporary = database + ".restore-" + Guid.NewGuid().ToString("N");
    try {
      using (var destination = CreateOwnerOnlyFile(temporary)) {
        backup.CopyTo(destination);
        destination.Flush(flushToDisk: true);
      }
      File.Delete(database + "-wal");
      File.Delete(database + "-shm");
      File.Move(temporary, database, overwrite: true);
    } finally {
      File.Delete(temporary);
    }
  }

  internal static void TryDeleteCookieBackup(string dataRoot, string attemptId, BuildCookieBackup? cookies) {
    if (cookies is not { Existed: true })
      return;
    try {
      string expected = CookieBackupPath(DatabaseBackupPath(dataRoot, attemptId));
      if (cookies.BackupPath is null || !SamePath(cookies.BackupPath, expected))
        return;
      CheckBackupDirectory(Path.GetDirectoryName(expected)!);
      using FileStream? backup = OpenOptionalRegularFile(expected);
      TryDeleteFile(expected, backup);
    } catch (Exception failure) when (failure is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException) {
      // Cleanup is best-effort, but an uncertain path is never followed or deleted.
    }
  }

  internal static void TryDeleteBackup(string dataRoot, BuildTrialState trial) {
    try {
      string dbBackupPath = ValidateBackupPaths(dataRoot, trial);
      CheckBackupDirectory(Path.GetDirectoryName(dbBackupPath)!);
      using FileStream? databaseBackup = OpenOptionalRegularFile(dbBackupPath);
      using FileStream? cookieBackup = trial.CookieBackup is { Existed: true }
          ? OpenOptionalRegularFile(trial.CookieBackup.BackupPath!) : null;
      TryDeleteFile(dbBackupPath, databaseBackup);
      TryDeleteFile(trial.CookieBackup?.BackupPath, cookieBackup);
    } catch (Exception failure) when (failure is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException) {
      // Cleanup is best-effort, but an uncertain path is never followed or deleted.
    }
  }

  internal static string ValidateBackupPaths(string dataRoot, BuildTrialState trial) {
    string expectedPath = DatabaseBackupPath(dataRoot, trial.AttemptId);
    if (!SamePath(trial.DbBackupPath, expectedPath))
      throw new InvalidOperationException("Build trial database backup path is invalid.");
    if (trial.CookieBackup is { } cookies && !SamePath(cookies.BackupPath, cookies.Existed ? CookieBackupPath(expectedPath) : null))
      throw new InvalidOperationException("Build trial cookie backup path is invalid.");
    return expectedPath;
  }

  // Compare the recorded path directly: normalizing a path containing a link and '..' can disguise a different file.
  private static bool SamePath(string? path, string? expected) =>
      string.Equals(path, expected, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

  internal static void CheckBackupDirectory(string directory) {
    if (OperatingSystem.IsWindows())
      _ = WindowsProfileLease.Identity(directory);
    else if (!UnixCommandFiles.OwnedPath(directory, directory: true))
      throw new InvalidOperationException("Build backup directory is unsafe or missing.");
  }

  private static FileStream? OpenOptionalRegularFile(string path) {
    try {
      return HostRecovery.OpenRegularFile(path);
    } catch (FileNotFoundException) {
      return null;
    }
  }

  private static void Cookies(string dataRoot, BuildCookieBackup? cookieBackup, Stream? backup) {
    if (cookieBackup is null)
      return;
    string target = Path.Combine(dataRoot, CookieFileName);
    if (!cookieBackup.Existed) {
      File.Delete(target);
      return;
    }
    CopyStreamAtomic(backup!, target, ".restore-");
  }

  private static void CopyStreamAtomic(Stream source, string targetPath, string tempSuffix) {
    string temporary = targetPath + tempSuffix + Guid.NewGuid().ToString("N");
    try {
      using (var destination = CreateOwnerOnlyFile(temporary)) {
        source.CopyTo(destination);
        destination.Flush(flushToDisk: true);
      }
      File.Move(temporary, targetPath, overwrite: true);
    } finally {
      File.Delete(temporary);
    }
  }

  private static FileStream CreateOwnerOnlyFile(string path) {
    if (OperatingSystem.IsWindows())
      return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write | FileSystemRights.Synchronize,
          FileShare.None, 4096, FileOptions.None, CurrentUserSecurity());
    return new FileStream(path, new FileStreamOptions {
      Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = OwnerOnlyFile
    });
  }

  [SupportedOSPlatform("windows")]
  private static FileSecurity CurrentUserSecurity() {
    using var identity = WindowsIdentity.GetCurrent();
    var user = identity.User ?? throw new InvalidOperationException("The current Windows user has no security identifier.");
    var security = new FileSecurity();
    security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
    security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
    return security;
  }

  private static void TryDeleteFile(string? path, FileStream? backup) {
    if (string.IsNullOrWhiteSpace(path) || backup is null ||
        OperatingSystem.IsMacOS() && !UnixCommandFiles.StillNamed(backup, path))
      return;
    try {
      File.Delete(path);
    } catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) {
      // State transition is already committed; a leftover backup is safe to remove later.
    }
  }
}
