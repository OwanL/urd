using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Urd.Server;

[SupportedOSPlatform("windows")]
internal static class WindowsCommandSetup {
  private static readonly string[] Commands = ["urd", "urd.exe", "urd.cmd", "urd.bat", "urd.com", "urd.ps1"];
  private const string Receipt = @"Software\Urd";
  private const string Value = "CommandDirectory";
  private const string Removed = "removed";
  private const string Failure = "Could not safely change the urd command. Check your user PATH and run Urd.Server.exe --cli setup to retry.";

  internal static int Run(string[] args) {
    if (args is not ["setup" or "remove"]) {
      Console.Error.WriteLine(CommandLine.Usage);
      return 2;
    }
    return Apply(args[0] == "remove", automatic: false, null);
  }

  internal static CommandSetup? Prepare(Dictionary<string, string> environment) =>
      Apply(remove: false, automatic: true, environment) == 0 ? new(() => Apply(remove: false, automatic: true, null)) : null;

  private static int Apply(bool remove, bool automatic, Dictionary<string, string>? preview) {
    try {
      using var mutex = new Mutex(false, @"Local\Urd-CommandSetup");
      try {
        if (!mutex.WaitOne(0))
          throw new IOException();
      } catch (AbandonedMutexException) {
        // Re-read both the receipt and PATH after an interrupted setup.
      }
      try {
        Update(remove, automatic, preview);
      } finally {
        mutex.ReleaseMutex();
      }
      return 0;
    } catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
        System.Security.SecurityException or NotSupportedException) {
      Console.Error.WriteLine($"{Failure} {error.Message}");
      return 1;
    }
  }

  private static void Update(bool remove, bool automatic, Dictionary<string, string>? preview) {
    using var settings = Registry.CurrentUser.OpenSubKey(Receipt);
    string? saved = settings?.GetValue(Value) as string;
    if (saved == Removed && (automatic || remove))
      return;
    if (remove && saved is null)
      throw new IOException("No registered command was found.");
    string directory = remove ? saved! : CommandDirectory();
    if (!Path.IsPathFullyQualified(directory) || directory.IndexOfAny([';', '%', '"']) >= 0 ||
        !directory.EndsWith(@"\app\cli", StringComparison.OrdinalIgnoreCase))
      throw new IOException();
    if (!remove && saved is not (null or Removed) && !directory.Equals(saved, StringComparison.OrdinalIgnoreCase)) {
      if (automatic)
        return;
      throw new IOException();
    }
    using var user = Registry.CurrentUser.OpenSubKey("Environment", writable: preview is null) ?? throw new IOException();
    // Environment.SetEnvironmentVariable expands existing %...% entries and loses REG_EXPAND_SZ.
    object? raw = user.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
    var kind = raw is null ? RegistryValueKind.ExpandString : user.GetValueKind("Path");
    if (kind is not (RegistryValueKind.String or RegistryValueKind.ExpandString))
      throw new IOException();
    string path = (string?)raw ?? "";
    string[] entries = path.Split(';');
    bool Same(string entry) => directory.Equals(entry, StringComparison.OrdinalIgnoreCase);
    bool present = entries.Any(Same);
    if (present && saved is null)
      throw new IOException();
    if (!remove) {
      if (automatic && saved is not null && !present)
        return;
      string current = Environment.GetEnvironmentVariable("PATH") ?? "";
      if (current.Split(';').Concat(Environment.ExpandEnvironmentVariables(path).Split(';'))
          .Where(entry => !Same(entry)).Any(HasCommand))
        throw new IOException();
      EnsureCommand(directory, create: preview is null);
      if (preview is not null) {
        if (!current.Split(';').Any(Same))
          preview["PATH"] = $"{current};{directory}";
        return;
      }
    }
    string updated = path;
    if (remove)
      updated = string.Join(';', entries.Where(entry => !Same(entry)));
    else if (!present)
      updated = path.Length == 0 ? directory : $"{path};{directory}";
    using var receipt = Registry.CurrentUser.CreateSubKey(Receipt);
    if (!remove)
      receipt.SetValue(Value, directory);
    if (updated != path) {
      if (!Equals(user.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames), raw))
        throw new IOException();
      user.SetValue("Path", updated, kind);
      const int broadcast = 0xffff, settingChange = 0x1a, abortIfHung = 2;
      _ = SendMessageTimeoutW(broadcast, settingChange, 0, "Environment", abortIfHung, 1000, out _);
    }
    if (remove)
      receipt.SetValue(Value, Removed);
  }

  private static bool HasCommand(string entry) => entry.Length > 0 &&
      Commands.Any(name => File.Exists(Path.Combine(entry.Trim('"'), name)));

  private static string CommandDirectory() {
    string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
    CommandSetup.CheckMaster(root);
    // Windows can report an 8.3 process path even when GetFullPath expanded the package directory.
    if (Environment.ProcessPath is not { } process || Identity(process) != Identity(Path.Combine(root, "app", "Urd.Server.exe")) ||
        !File.Exists(Path.Combine(root, "app", "portable")))
      throw new IOException("The running server does not match a portable package.");
    return Path.Combine(root, "app", "cli");
  }

  // The launcher also forwards CLI arguments directly, without shell parsing. Keep
  // its second name inside the package; removal only needs to unregister PATH.
  private static void EnsureCommand(string directory, bool create) {
    string launcher = Path.GetFullPath(Path.Combine(directory, "..", "..", "Start.exe"));
    string command = Path.Combine(directory, "urd.exe");
    if (!File.Exists(launcher))
      throw new IOException();
    if (Directory.Exists(directory)) {
      if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint) ||
          Directory.EnumerateFileSystemEntries(directory).Any(entry => entry != command))
        throw new IOException();
      if (File.Exists(command)) {
        if (File.GetAttributes(command).HasFlag(FileAttributes.ReparsePoint) || Identity(command) != Identity(launcher))
          throw new IOException();
        return;
      }
    }
    if (!create)
      return;
    Directory.CreateDirectory(directory);
    if (!CreateHardLinkW(command, launcher, 0))
      throw new IOException($"Could not link urd.exe (Windows error {Marshal.GetLastPInvokeError()}).");
  }

  private static (ulong Volume, Guid Id) Identity(string path) {
    using var handle = File.OpenHandle(path);
    const int fileIdInfo = 18;
    if (!GetFileInformationByHandleEx(handle, fileIdInfo, out var identity, 24))
      throw new IOException();
    return (identity.Volume, identity.Id);
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct FileIdentity {
    internal ulong Volume;
    internal Guid Id;
  }

  [DllImport("kernel32.dll")]
  private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out FileIdentity identity, uint size);

  [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
  private static extern bool CreateHardLinkW(string command, string launcher, nint security);

  [DllImport("user32.dll", CharSet = CharSet.Unicode)]
  private static extern nint SendMessageTimeoutW(nint window, uint message, nuint parameter, string setting,
      uint flags, uint timeout, out nuint result);
}
