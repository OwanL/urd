using System.Text.Json;

namespace Urd.Server;

[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal sealed class UnixCommandSetup {
  private static readonly string[] BashLoginFiles = [".bash_profile", ".bash_login", ".profile"];
  private const string Failure = "Could not safely change the urd command. Check ~/.local/bin, PATH and shell startup files; run Urd.Server --cli setup to retry.";
  private readonly string home, bin, command, receipt;

  private UnixCommandSetup() {
    home = Environment.GetEnvironmentVariable("HOME") ?? "";
    if (!Path.IsPathFullyQualified(home) || home.Contains(':') || home.Any(char.IsControl) ||
        home != Path.GetFullPath(home) || !UnixCommandFiles.OwnedPath(home, true))
      throw new IOException();
    bin = Path.Combine(home, ".local/bin");
    command = Path.Combine(bin, "urd");
    receipt = Path.Combine(bin, ".urd-setup");
  }

  private bool CheckDirectories(bool create) {
    foreach (string directory in new[] { Path.Combine(home, ".local"), bin }) {
      if (!Path.Exists(directory)) {
        if (!create)
          return false;
        // Do not create even empty directories for a collision or an unsupported shell.
        _ = Plan();
        Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
      }
      if (!UnixCommandFiles.OwnedPath(directory, true))
        throw new IOException();
    }
    return true;
  }

  internal static int Run(string[] args) {
    if (args is not (["setup" or "remove"] or ["setup", "--master", _])) {
      Console.Error.WriteLine(CommandLine.Usage);
      return 2;
    }
    try {
      bool remove = args is ["remove"];
      if (!remove)
        CheckTarget(args.Length == 3 ? args[2] : null);
      var setup = new UnixCommandSetup();
      setup.Apply(remove, automatic: false);
      return 0;
    } catch (Exception failure) when (Expected(failure)) {
      Console.Error.WriteLine(Failure);
      return 1;
    }
  }

  private static bool Expected(Exception error) => error is IOException or UnauthorizedAccessException or
      ArgumentException or JsonException or EntryPointNotFoundException or NotSupportedException;

  private static void CheckTarget(string? repository) {
    string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
    string server = Path.Combine(root, "app/Urd.Server");
    if (Environment.ProcessPath != server || server.Any(char.IsControl))
      throw new IOException();
    // A package unpacked in builds/ is a version of that master, not a new master.
    CommandSetup.CheckMaster(repository ?? root);
    if (repository is null) {
      if (!UnixCommandFiles.OwnedPath(Path.Combine(root, "app/portable"), false))
        throw new IOException();
    } else if (!Path.IsPathFullyQualified(repository) || Path.GetDirectoryName(root) != Path.Combine(Path.GetFullPath(repository), "builds") ||
        !File.Exists(Path.Combine(repository, "source/Urd.slnx"))) {
      throw new IOException();
    }
  }

  // SessionToolCatalog freezes this environment before Kestrel binds. Check the plan here,
  // but do not publish the command or edit a startup file until the server is listening.
  internal static UnixCommandSetup? Prepare(Dictionary<string, string> environment, string? pid) {
    if (pid != Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture) ||
        !environment.TryGetValue("PATH", out string? path) || path.Length == 0)
      return null;
    try {
      CheckTarget(null);
      var setup = new UnixCommandSetup();
      using var guard = setup.CheckDirectories(create: false) ? UnixCommandFiles.LockDirectory(setup.bin) : null;
      var saved = guard is null ? null : setup.ReadReceipt();
      if (saved is { Installing: false }) {
        // A completed setup is never repaired implicitly, even in the agent environment.
        if (saved.Removed || path.Split(':').Contains(setup.bin) || !setup.HasShim(saved) || !File.Exists(saved.Server) ||
            !File.GetUnixFileMode(setup.command).HasFlag(UnixFileMode.UserExecute) ||
            setup.CheckShell(saved, allowExisting: true) is not null)
          return null;
      } else {
        if (saved is not null && saved.Server != Environment.ProcessPath)
          return null;
        if (saved is not null && !setup.HasShim(saved))
          _ = setup.Plan();
        setup.CheckShell(saved ?? setup.Plan(), allowExisting: saved is not null);
      }
      if (!path.Split(':').Contains(setup.bin))
        environment["PATH"] = $"{path}:{setup.bin}";
      return saved is { Installing: false } ? null : setup;
    } catch (Exception failure) when (Expected(failure)) {
      Console.Error.WriteLine(Failure);
      return null;
    }
  }

  internal void Install() {
    try {
      Apply(remove: false, automatic: true);
    } catch (Exception failure) when (Expected(failure)) {
      Console.Error.WriteLine(Failure);
    }
  }

  private CommandRegistration? ReadReceipt() {
    if (!Path.Exists(receipt))
      return null;
    using var file = UnixCommandFiles.OpenRegularFile(receipt);
    if (!UnixCommandFiles.OwnedPath(receipt, false) || file.Length > 32768 ||
        JsonSerializer.Deserialize<CommandRegistration>(file) is not { Server: not null } saved ||
        !Path.IsPathFullyQualified(saved.Server) || saved.Server.Any(char.IsControl) ||
        !saved.Server.EndsWith("/app/Urd.Server", StringComparison.Ordinal))
      throw new IOException();
    return saved;
  }

  private bool HasShim(CommandRegistration saved) {
    if (!Path.Exists(command))
      return false;
    using var file = UnixCommandFiles.OpenRegularFile(command);
    byte[] expected = saved.Shim;
    if (!UnixCommandFiles.OwnedPath(command, false) || file.Length != expected.Length)
      throw new IOException();
    byte[] actual = new byte[expected.Length];
    file.ReadExactly(actual);
    if (!actual.AsSpan().SequenceEqual(expected))
      throw new IOException();
    return true;
  }

  private CommandRegistration Plan() {
    string[] path = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':');
    if (Path.Exists(command) || path.Any(entry => Path.Exists(Path.Combine(entry, "urd"))))
      throw new IOException();
    string? startup = path.Contains(bin) ? null : Path.GetFileName(Environment.GetEnvironmentVariable("SHELL")) switch {
      "bash" when OperatingSystem.IsMacOS() => BashLoginFiles
          .FirstOrDefault(name => Path.Exists(Path.Combine(home, name))) ?? ".bash_profile",
      "bash" => ".bashrc",
      "zsh" when Environment.GetEnvironmentVariable("ZDOTDIR") is null => ".zshrc",
      "fish" when Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is null => ".config/fish/config.fish",
      _ => throw new IOException()
    };
    if (startup is not null)
      _ = StartupPath(startup);
    return new CommandRegistration(Environment.ProcessPath!, startup);
  }

  private void Apply(bool remove, bool automatic) {
    if (!CheckDirectories(create: !remove))
      throw new IOException();
    using var guard = UnixCommandFiles.LockDirectory(bin);
    var saved = ReadReceipt();
    if (automatic && saved is { Installing: false } || remove && saved?.Removed == true)
      return;
    if (remove && saved is null)
      throw new IOException();
    bool repair = saved is { Removed: false };
    var registration = repair ? saved! : Plan();
    if (!remove && registration.Server != Environment.ProcessPath)
      throw new IOException();
    bool installed = repair && HasShim(registration);
    if (!remove && repair && !installed)
      _ = Plan();
    var edit = CheckShell(registration, allowExisting: repair, remove: remove);
    if (!remove && !repair)
      Publish(receipt, JsonSerializer.SerializeToUtf8Bytes(registration with { Installing = true }), replace: saved is not null);
    if (!remove && !installed)
      Publish(command, registration.Shim, replace: false);
    if (edit is not null)
      Publish(edit.Path, edit.Updated, replace: !edit.Create, edit);
    if (remove && installed)
      File.Delete(command);
    Publish(receipt, JsonSerializer.SerializeToUtf8Bytes(registration with { Removed = remove, Installing = false }), replace: true);
  }

  private static void Publish(string destination, byte[] bytes, bool replace, ShellEdit? edit = null) {
    string temporary = destination + "." + Path.GetRandomFileName();
    using var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    try {
      File.SetUnixFileMode(file.SafeFileHandle, UnixFileMode.UserRead | UnixFileMode.UserWrite);
      file.Write(bytes);
      file.Flush();
      if (edit is { Create: false }) {
        // Keep user changes, including text added after our block. Refuse stale snapshots.
        using var current = UnixCommandFiles.OpenRegularFile(destination);
        if (File.GetUnixFileMode(current.SafeFileHandle) != edit.Mode || !ReadShell(current).AsSpan().SequenceEqual(edit.Original))
          throw new IOException();
        File.SetUnixFileMode(file.SafeFileHandle, edit.Mode);
      } else if (Path.GetFileName(destination) == "urd") {
        File.SetUnixFileMode(file.SafeFileHandle, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
      }
      File.Move(temporary, destination, replace);
    } finally {
      File.Delete(temporary);
    }
  }

  private string StartupPath(string startup) {
    if (startup is not (".bashrc" or ".zshrc" or ".config/fish/config.fish") &&
        !(OperatingSystem.IsMacOS() && startup is ".bash_profile" or ".bash_login" or ".profile"))
      throw new IOException();
    if (startup == ".config/fish/config.fish" && (!UnixCommandFiles.OwnedPath(Path.Combine(home, ".config"), true) ||
        !UnixCommandFiles.OwnedPath(Path.Combine(home, ".config/fish"), true)))
      throw new IOException();
    string path = Path.Combine(home, startup);
    if (!(OperatingSystem.IsMacOS() && !Path.Exists(path)) && !UnixCommandFiles.OwnedPath(path, false))
      throw new IOException();
    return path;
  }

  private sealed record ShellEdit(string Path, UnixFileMode Mode, byte[] Original, byte[] Updated, bool Create = false);

  private ShellEdit? CheckShell(CommandRegistration registration, bool allowExisting, bool remove = false) {
    if (registration.Startup is null)
      return null;
    string path = StartupPath(registration.Startup);
    if (OperatingSystem.IsMacOS() && !Path.Exists(path))
      return remove ? null : new(path, UnixFileMode.UserRead | UnixFileMode.UserWrite, [], registration.Block, Create: true);
    using var file = UnixCommandFiles.OpenRegularFile(path);
    UnixFileMode mode = File.GetUnixFileMode(file.SafeFileHandle);
    if (!mode.HasFlag(UnixFileMode.UserWrite))
      throw new IOException();
    byte[] contents = ReadShell(file);
    byte[] block = registration.Block;
    int index = contents.AsSpan().IndexOf(block);
    if (index >= 0 && !allowExisting)
      throw new IOException();
    byte[] original = contents;
    if (index >= 0) {
      int end = index + block.Length;
      // The block supplied a line break that an appended command may now rely on.
      bool keepNewline = index > 0 && contents[index - 1] != '\n' && end < contents.Length && contents[end] != '\n';
      original = [.. contents.AsSpan(0, keepNewline ? index + 1 : index), .. contents.AsSpan(end)];
    }
    if (original.AsSpan().IndexOf("# Urd command"u8) >= 0 || (index < 0 && contents.Length + block.Length > 1024 * 1024))
      throw new IOException();
    if (remove)
      return index < 0 ? null : new(path, mode, contents, original);
    return index >= 0 ? null : new(path, mode, contents, [.. contents, .. block]);
  }

  private static byte[] ReadShell(FileStream file) {
    if (file.Length > 1024 * 1024)
      throw new IOException();
    byte[] contents = new byte[file.Length];
    file.ReadExactly(contents);
    return contents;
  }
}
