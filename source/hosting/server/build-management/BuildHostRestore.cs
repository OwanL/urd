using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Urd.Server;

internal static class BuildHostRestore {
  internal const string CookieFileName = "playwright-profile.cookies.json";
  private const UnixFileMode OwnerOnlyFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
  private const UnixFileMode OwnerOnlyDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

  internal static string DatabaseBackupPath(string dataRoot, string attemptId) =>
      Path.Combine(dataRoot, "host-backups", attemptId + ".sqlite");

  // A custom host state file can point at a different profile. Never consume its backups.
  internal static void CheckTrialProfile(string dataRoot, BuildTrialState trial) {
    if (string.IsNullOrEmpty(trial.AttemptId) || Path.GetFileName(trial.AttemptId) != trial.AttemptId ||
        trial.DbBackupPath != DatabaseBackupPath(dataRoot, trial.AttemptId) ||
        trial.CookieBackup?.BackupPath is { } cookies && cookies != CookieBackupPath(trial.DbBackupPath))
      throw new InvalidOperationException("Trial backups do not match this profile. Check --state-file and --data-root.");
  }

  internal static string CookieBackupPath(string dbBackupPath) =>
      dbBackupPath.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase)
          ? dbBackupPath[..^".sqlite".Length] + ".cookies.json"
          : dbBackupPath + ".cookies.json";

  internal static void EnsureBackupDirectory(string backupPath) {
    string? directory = Path.GetDirectoryName(backupPath);
    if (string.IsNullOrEmpty(directory))
      return;
    if (OperatingSystem.IsWindows())
      Directory.CreateDirectory(directory);
    else
      Directory.CreateDirectory(directory, OwnerOnlyDirectory);
  }

  // The caller holds the profile lease after server drain.
  internal static BuildCookieBackup CaptureCookies(string dataRoot, string cookieBackupPath) {
    string sourcePath = Path.Combine(dataRoot, CookieFileName);
    FileStream source;
    try {
      source = File.OpenRead(sourcePath);
    } catch (FileNotFoundException) {
      return new BuildCookieBackup(false, null);
    }
    using (source) {
      EnsureBackupDirectory(cookieBackupPath);
      CopyStreamAtomic(source, cookieBackupPath, ".tmp-");
    }
    return new BuildCookieBackup(true, cookieBackupPath);
  }

  // The caller holds the profile lease until the restored state is committed.
  internal static void Profile(string dataRoot, string dbBackupPath, BuildCookieBackup? cookieBackup) {
    if (!File.Exists(dbBackupPath))
      throw new FileNotFoundException("Database backup is missing.", dbBackupPath);
    if (cookieBackup is { Existed: true }) {
      if (string.IsNullOrWhiteSpace(cookieBackup.BackupPath))
        throw new InvalidOperationException("Cookie backup path is missing.");
      if (!File.Exists(cookieBackup.BackupPath))
        throw new FileNotFoundException("Cookie backup is missing.", cookieBackup.BackupPath);
    }
    Database(dataRoot, dbBackupPath);
    Cookies(dataRoot, cookieBackup);
  }

  // The caller holds the profile lease until the restored state is committed.
  internal static void Database(string dataRoot, string backupPath) {
    string database = Path.Combine(dataRoot, "urd.sqlite");
    string temporary = database + ".restore-" + Guid.NewGuid().ToString("N");
    try {
      using (var source = File.OpenRead(backupPath))
      using (var destination = CreateOwnerOnlyFile(temporary)) {
        source.CopyTo(destination);
        destination.Flush(flushToDisk: true);
      }
      File.Delete(database + "-wal");
      File.Delete(database + "-shm");
      File.Move(temporary, database, overwrite: true);
    } finally {
      File.Delete(temporary);
    }
  }

  internal static void TryDeleteBackup(string? dbBackupPath, BuildCookieBackup? cookieBackup) {
    TryDeleteFile(dbBackupPath);
    TryDeleteFile(cookieBackup?.BackupPath);
  }

  private static void Cookies(string dataRoot, BuildCookieBackup? cookieBackup) {
    if (cookieBackup is null)
      return;
    string target = Path.Combine(dataRoot, CookieFileName);
    if (!cookieBackup.Existed) {
      File.Delete(target);
      return;
    }
    using var source = File.OpenRead(cookieBackup.BackupPath!);
    CopyStreamAtomic(source, target, ".restore-");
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

  private static void TryDeleteFile(string? path) {
    if (string.IsNullOrWhiteSpace(path))
      return;
    try {
      File.Delete(path);
    } catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) {
      // State transition is already committed; a leftover backup is safe to remove later.
    }
  }
}
