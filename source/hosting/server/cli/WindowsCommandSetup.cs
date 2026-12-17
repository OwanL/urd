using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace Urd.Server;

internal interface IWindowsCommandSetupStore {
  string? ReadReceipt(string name);
  void WriteReceipt(string name, string value);
  void DeleteReceipt(string name);
  (string? Path, RegistryValueKind Kind) ReadUserPath();
  void WriteUserPath(string? expectedPath, string updatedPath, RegistryValueKind kind);
}

[SupportedOSPlatform("windows")]
internal static class WindowsCommandSetup {
  private const string Receipt = @"Software\Urd";
  private const string DirectoryValue = "CommandDirectory";
  private const string StateValue = "CommandState";
  private const string Removed = "removed";
  private const string CommandName = "urd.exe";
  private const string TargetName = ".urd-target";
  private const string Failure = "Could not safely change the urd command. Check your user PATH and run Urd.Server.exe --cli setup to retry.";
  private static readonly string[] Commands = ["urd", "urd.exe", "urd.cmd", "urd.bat", "urd.com", "urd.ps1"];
  private static readonly UTF8Encoding StrictUtf8 = new(false, true);

  internal static int Run(string[] args) {
    if (args is not ["setup" or "remove"]) {
      Console.Error.WriteLine(CommandLine.Usage);
      return 2;
    }
    return Apply(args[0] == "remove", automatic: false);
  }

  internal static void Install() {
    if (Environment.GetEnvironmentVariable("URD_SKIP_CLI_SETUP") != "1")
      _ = Apply(remove: false, automatic: true);
  }

  internal static bool HasCommand(string entry) => entry.Length > 0 &&
      Commands.Any(name => File.Exists(Path.Combine(entry.Trim().Trim('"'), name)));

  internal static bool IsRegistered(string directory, IWindowsCommandSetupStore? store = null) {
    try {
      store ??= new RegistryStore();
      string command = Path.Combine(directory, CommandName);
      if (IsReparsePoint(command) || !File.Exists(command))
        return false;
      // Check the dispatcher, not the target: a moved runtime must still be repairable.
      if (ReadState(store) is { Removing: false, Directory: { } owned, LauncherHash: { } hash } && SameDirectory(directory, owned))
        return Hash(command) == hash;
      string? saved = store.ReadReceipt(DirectoryValue);
      return saved is not null && SameDirectory(saved, directory) &&
          saved.EndsWith(Path.Combine("app", "cli"), StringComparison.OrdinalIgnoreCase) &&
          Hash(command) == Hash(Path.Combine(directory, "..", "..", "Start.exe"));
    } catch (Exception error) when (Expected(error)) {
      return false;
    }
  }

  private static bool Expected(Exception error) => error is IOException or UnauthorizedAccessException or ArgumentException or
      System.Security.SecurityException or NotSupportedException or CryptographicException or JsonException;

  internal static void Update(IWindowsCommandSetupStore store, string commandDirectory, string? currentTarget,
      string? launcher, string processPath, bool remove, bool automatic) {
    string directory = Path.GetFullPath(commandDirectory);
    if (remove) {
      Remove(store, directory);
      return;
    }

    string? saved = store.ReadReceipt(DirectoryValue);
    RegistrationState? state = ReadState(store);
    if (automatic && (saved?.Equals(Removed, StringComparison.OrdinalIgnoreCase) == true || state?.Removing == true))
      return;
    if (state?.Removing == true)
      throw new IOException("A previous removal is incomplete. Run Urd.Server.exe --cli remove to retry it.");
    if (currentTarget is null || launcher is null)
      throw new IOException("The running server or launcher could not be identified.");

    string target = ValidateTarget(currentTarget);
    launcher = Path.GetFullPath(launcher);
    if (!File.Exists(launcher) || IsReparsePoint(launcher))
      throw new IOException("The matching Start.exe was not found.");
    string? registered = ReadOwnedDirectory(saved, directory);
    bool ownsStable = state is { Removing: false } && SameDirectory(state.Directory ?? "", directory) && IsHash(state.LauncherHash);
    string command = Path.Combine(directory, CommandName);
    string targetFile = Path.Combine(directory, TargetName);
    CheckDirectory(directory);
    string? oldHash = File.Exists(command) ? Hash(command) : null;
    string? oldTarget = ReadTarget(targetFile);
    if (ownsStable) {
      if (IsReparsePoint(command) || oldHash is not null && oldHash != state!.LauncherHash)
        throw new IOException("The saved urd.exe no longer matches its ownership receipt.");
      if (oldTarget is not null && !SameAny(oldTarget, state!.Target, state.PreviousTarget))
        throw new IOException("The saved .urd-target no longer matches its ownership receipt.");
    } else if (PathExists(command) || PathExists(targetFile)) {
      throw new IOException("The stable Urd command files already exist without an ownership receipt.");
    }

    if (!automatic && ownsStable && File.Exists(oldTarget))
      target = oldTarget;
    var (rawPath, pathKind) = ReadValidUserPath(store);
    CheckForForeignCommands(processPath, rawPath, pathKind, directory, ownsStable, registered);

    // Preserve the previous file identities in the single recovery record. A retry can
    // finish after any copy, pointer or PATH write without claiming unrelated files.
    string hash = oldHash ?? Hash(launcher);
    var nextState = new RegistrationState(directory, target, hash, oldTarget, Removing: false, PreviousDirectory: null);
    store.WriteReceipt(StateValue, JsonSerializer.Serialize(nextState));
    Directory.CreateDirectory(directory);
    CheckDirectory(directory);
    // Keep a stable dispatcher. On Windows it may still be executing during `urd start`.
    if (oldHash is null)
      AtomicWrite(command, temporary => File.Copy(launcher, temporary), overwrite: false);
    if (target != oldTarget)
      AtomicWrite(targetFile, temporary => File.WriteAllBytes(temporary, StrictUtf8.GetBytes(target + "\n")), overwrite: oldTarget is not null);

    var (currentPath, currentKind) = ReadValidUserPath(store);
    CheckForForeignCommands(processPath, currentPath, currentKind, directory, ownsStable, registered);
    string updated = AddRegistration(currentPath, directory, registered, currentKind);
    if (!string.Equals(updated, currentPath ?? "", StringComparison.Ordinal))
      store.WriteUserPath(currentPath, updated, currentKind);

    store.WriteReceipt(DirectoryValue, directory);
  }

  private static int Apply(bool remove, bool automatic) {
    try {
      using var mutex = new Mutex(false, @"Local\Urd-CommandSetup");
      try {
        if (!mutex.WaitOne(0))
          throw new IOException();
      } catch (AbandonedMutexException) {
        // Re-read the receipt and PATH after an interrupted setup.
      }
      try {
        var store = new RegistryStore();
        string directory = StableDirectory();
        if (remove)
          Update(store, directory, null, null, Environment.GetEnvironmentVariable("PATH") ?? "", remove: true, automatic: false);
        else {
          string target = CurrentTarget();
          Update(store, directory, target, FindLauncher(target), Environment.GetEnvironmentVariable("PATH") ?? "",
              remove: false, automatic);
        }
      } finally {
        mutex.ReleaseMutex();
      }
      return 0;
    } catch (Exception error) when (Expected(error)) {
      Console.Error.WriteLine($"{Failure} {error.Message}");
      return 1;
    }
  }

  private static void Remove(IWindowsCommandSetupStore store, string directory) {
    string? saved = store.ReadReceipt(DirectoryValue);
    RegistrationState? state = ReadState(store);
    if (saved?.Equals(Removed, StringComparison.OrdinalIgnoreCase) == true && state?.Removing != true)
      return;
    string? registered = ReadOwnedDirectory(saved, directory);
    if (state is not null && state.Directory is not null && !SameDirectory(state.Directory, directory))
      throw new IOException("The saved Urd command state is invalid.");
    bool ownsStable = state is not null && SameDirectory(state.Directory ?? "", directory) && IsHash(state.LauncherHash);
    if (registered is null && state is null)
      throw new IOException("No registered command was found.");
    if (state is not null && !state.Removing && state.Directory is not null && !ownsStable)
      throw new IOException("The saved Urd command state is incomplete.");

    string target = Path.Combine(directory, TargetName);
    if (ownsStable) {
      CheckDirectory(directory);
      string command = Path.Combine(directory, CommandName);
      if (IsReparsePoint(command) || File.Exists(command) && Hash(command) != state!.LauncherHash ||
          ReadTarget(target) is { } active && !SameAny(active, state!.Target, state.PreviousTarget))
        throw new IOException("Refusing to remove a changed command.");
    }
    string? previousDirectory = registered ?? state?.PreviousDirectory;
    if (previousDirectory is not null)
      previousDirectory = ReadOwnedDirectory(previousDirectory, directory);
    state = state is null ? new RegistrationState(null, null, null, null, true, previousDirectory)
        : state with { Removing = true, PreviousDirectory = previousDirectory };
    store.WriteReceipt(StateValue, JsonSerializer.Serialize(state));
    store.WriteReceipt(DirectoryValue, Removed);

    var (rawPath, pathKind) = ReadValidUserPath(store);
    string updated = RemoveRegistration(rawPath, [previousDirectory, ownsStable ? directory : null], pathKind);
    if (!string.Equals(updated, rawPath ?? "", StringComparison.Ordinal))
      store.WriteUserPath(rawPath, updated, pathKind);
    if (!ownsStable) {
      store.DeleteReceipt(StateValue);
      return;
    }
    // `urd remove` is itself running through urd.exe. Leave that locked file inert,
    // with its ownership hash for a later explicit reinstall.
    File.Delete(target);
    store.WriteReceipt(StateValue, JsonSerializer.Serialize(state with { Removing = false, PreviousDirectory = null }));
  }

  private static void CheckForForeignCommands(string processPath, string? userPath, RegistryValueKind kind,
      string directory, bool ownsStable, string? registered) {
    string pathToCheck = kind == RegistryValueKind.ExpandString
        ? Environment.ExpandEnvironmentVariables(userPath ?? "") : userPath ?? "";
    string[] entries = processPath.Split(';').Concat(pathToCheck.Split(';')).ToArray();
    if (!ownsStable && entries.Any(entry => SameDirectory(entry, directory)))
      throw new IOException("The Urd command directory is already present on PATH without an ownership receipt.");
    foreach (string entry in entries) {
      if (entry.Length == 0 || CommandSetup.IsAgentDirectory(entry.Trim().Trim('\"')) ||
          SameDirectory(entry, directory) && ownsStable || registered is not null && SameDirectory(entry, registered))
        continue;
      if (HasCommand(entry))
        throw new IOException($"A foreign urd command already exists in '{entry.Trim().Trim('"')}'.");
    }
  }

  private static string AddRegistration(string? path, string directory, string? registered, RegistryValueKind kind) {
    var entries = string.IsNullOrEmpty(path) ? [] : path.Split(';').ToList();
    if (registered is not null && !SameDirectory(registered, directory))
      entries.RemoveAll(entry => SamePathEntry(entry, registered, kind));
    if (!entries.Any(entry => SamePathEntry(entry, directory, kind)))
      entries.Add(directory);
    return string.Join(';', entries);
  }

  private static string RemoveRegistration(string? path, string?[] directories, RegistryValueKind kind) => string.IsNullOrEmpty(path) ? path ?? "" :
      string.Join(';', path.Split(';').Where(entry => !directories.Where(value => value is not null)
          .Any(value => SamePathEntry(entry, value!, kind))));

  private static bool SamePathEntry(string entry, string directory, RegistryValueKind kind) =>
      SameDirectory(entry, directory) || kind == RegistryValueKind.ExpandString &&
          SameDirectory(Environment.ExpandEnvironmentVariables(entry), directory);

  private static void AtomicWrite(string destination, Action<string> write, bool overwrite) {
    string temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".{Path.GetFileName(destination)}.{Guid.NewGuid():N}.tmp");
    try {
      write(temporary);
      File.Move(temporary, destination, overwrite);
    } finally {
      if (File.Exists(temporary))
        File.Delete(temporary);
    }
  }

  private static void CheckDirectory(string directory) {
    if (PathExists(directory) && (!Directory.Exists(directory) || IsReparsePoint(directory)))
      throw new IOException("The stable Urd command directory is not a regular directory.");
  }

  private static string? ReadTarget(string path) {
    if (!PathExists(path))
      return null;
    if (IsReparsePoint(path) || new FileInfo(path).Length is 0 or > 32768)
      throw new IOException("Invalid .urd-target file.");
    string content = StrictUtf8.GetString(File.ReadAllBytes(path));
    if (!content.EndsWith('\n') || !IsValidRecordedTarget(content[..^1]))
      throw new IOException("Invalid .urd-target file.");
    return content[..^1];
  }

  private static string ValidateTarget(string target) {
    if (!IsValidRecordedTarget(target) || !File.Exists(target))
      throw new IOException("The app/Urd.Server.exe target is invalid or missing.");
    return Path.GetFullPath(target);
  }

  private static string CurrentTarget() => Environment.ProcessPath is { } process
      ? ValidateTarget(process) : throw new IOException("The running server path is unavailable.");

  private static string FindLauncher(string target) {
    string appDirectory = Path.GetDirectoryName(target) ?? throw new IOException("The running server directory is unavailable.");
    if (!Path.GetFileName(appDirectory).Equals("app", StringComparison.OrdinalIgnoreCase))
      throw new IOException("The running server is not under an app directory.");
    DirectoryInfo root = Directory.GetParent(appDirectory) ?? throw new IOException("The app root is unavailable.");
    var candidates = new List<string> { Path.Combine(root.FullName, "Start.exe") };
    if (root.Name.Equals("custom", StringComparison.OrdinalIgnoreCase) && root.Parent is { } parent)
      candidates.Add(Path.Combine(parent.FullName, "Start.exe"));
    return candidates.FirstOrDefault(path => File.Exists(path) && !IsReparsePoint(path)) is { } launcher
        ? Path.GetFullPath(launcher) : throw new IOException("The matching Start.exe was not found next to the app.");
  }

  private static string StableDirectory() {
    string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    return string.IsNullOrWhiteSpace(local) ? throw new IOException("The local application data directory is unavailable.") :
        Path.GetFullPath(Path.Combine(local, "Urd", "bin"));
  }

  private static string? ReadOwnedDirectory(string? value, string stableDirectory) {
    if (string.IsNullOrEmpty(value) || value.Equals(Removed, StringComparison.OrdinalIgnoreCase))
      return null;
    if (!Path.IsPathFullyQualified(value) || value.IndexOfAny([';', '%', '"']) >= 0)
      throw new IOException("The saved command directory receipt is invalid.");
    string full = Path.GetFullPath(value);
    if (SameDirectory(full, stableDirectory) || full.EndsWith(Path.Combine("app", "cli"), StringComparison.OrdinalIgnoreCase))
      return full;
    throw new IOException("The saved command directory is not a Urd registration.");
  }

  private static RegistrationState? ReadState(IWindowsCommandSetupStore store) {
    string? json = store.ReadReceipt(StateValue);
    if (json is null)
      return null;
    RegistrationState state = JsonSerializer.Deserialize<RegistrationState>(json) ?? throw new IOException("The command receipt is invalid.");
    return state;
  }

  private static (string? Path, RegistryValueKind Kind) ReadValidUserPath(IWindowsCommandSetupStore store) {
    var value = store.ReadUserPath();
    return value.Kind is RegistryValueKind.String or RegistryValueKind.ExpandString
        ? value : throw new IOException("The user PATH has an unsupported registry type.");
  }

  private static bool IsValidRecordedTarget(string? target) => target is not null && Path.IsPathFullyQualified(target) &&
      target.IndexOfAny(['\r', '\n', '\0']) < 0 && Path.GetFileName(target).Equals("Urd.Server.exe", StringComparison.OrdinalIgnoreCase);
  private static bool IsHash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
  private static bool SameAny(string actual, string? first, string? second) =>
      first is not null && SameDirectory(actual, first) || second is not null && SameDirectory(actual, second);
  private static string Hash(string path) {
    using var stream = File.OpenRead(path);
    return Convert.ToHexString(SHA256.HashData(stream));
  }

  private static bool PathExists(string path) {
    try { _ = File.GetAttributes(path); return true; }
    catch (FileNotFoundException) { return false; }
    catch (DirectoryNotFoundException) { return false; }
  }

  private static bool IsReparsePoint(string path) => PathExists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
  private static bool SameDirectory(string left, string right) => left.Length != 0 && right.Length != 0 &&
      Normalize(left).Equals(Normalize(right), StringComparison.OrdinalIgnoreCase);
  private static string Normalize(string value) {
    try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(value.Trim().Trim('"'))); }
    catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) {
      return value.Trim().Trim('"').TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
  }

  private sealed record RegistrationState(string? Directory, string? Target, string? LauncherHash, string? PreviousTarget,
      bool Removing, string? PreviousDirectory);

  private sealed class RegistryStore : IWindowsCommandSetupStore {
    public string? ReadReceipt(string name) {
      using var key = Registry.CurrentUser.OpenSubKey(Receipt);
      return key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
    }
    public void WriteReceipt(string name, string value) {
      using var key = Registry.CurrentUser.CreateSubKey(Receipt) ?? throw new IOException();
      key.SetValue(name, value, RegistryValueKind.String);
      key.Flush();
    }
    public void DeleteReceipt(string name) {
      using var key = Registry.CurrentUser.OpenSubKey(Receipt, writable: true);
      if (key is null) return;
      key.DeleteValue(name, throwOnMissingValue: false);
      key.Flush();
    }
    public (string? Path, RegistryValueKind Kind) ReadUserPath() {
      using var key = Registry.CurrentUser.OpenSubKey("Environment") ?? throw new IOException();
      return ReadUserPath(key);
    }
    private static (string? Path, RegistryValueKind Kind) ReadUserPath(RegistryKey key) {
      if (!key.GetValueNames().Contains("Path", StringComparer.OrdinalIgnoreCase))
        return (null, RegistryValueKind.ExpandString);
      RegistryValueKind kind = key.GetValueKind("Path");
      if (kind is not (RegistryValueKind.String or RegistryValueKind.ExpandString) ||
          key.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string path)
        throw new IOException("The user PATH is not a string.");
      return (path, kind);
    }
    public void WriteUserPath(string? expectedPath, string updatedPath, RegistryValueKind kind) {
      using var key = Registry.CurrentUser.OpenSubKey("Environment", writable: true) ?? throw new IOException();
      if (ReadUserPath(key) != (expectedPath, kind))
        throw new IOException("The user PATH changed while Urd setup was in progress.");
      key.SetValue("Path", updatedPath, kind);
      key.Flush();
      const int broadcast = 0xffff, settingChange = 0x1a, abortIfHung = 2;
      _ = SendMessageTimeoutW(broadcast, settingChange, 0, "Environment", abortIfHung, 1000, out _);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern nint SendMessageTimeoutW(nint window, uint message, nuint parameter, string setting,
        uint flags, uint timeout, out nuint result);
  }
}
