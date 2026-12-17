using System.Text;
using System.Text.Json;

namespace Urd.Server;

[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal sealed class UnixCommandSetup {
  private static readonly string[] BashLoginFiles = [".bash_profile", ".bash_login", ".profile"];
  private const string Failure = "Could not safely change the urd command. Check ~/.local/bin, PATH and shell startup files; run Urd.Server --cli setup to retry.";
  private readonly string home, bin, command, receipt, target;

  private UnixCommandSetup(string? userHome = null) {
    home = userHome ?? Environment.GetEnvironmentVariable("HOME") ?? "";
    if (!Path.IsPathFullyQualified(home) || home.Contains(':') || home.Any(char.IsControl) ||
        home != Path.GetFullPath(home) || !UnixCommandFiles.OwnedPath(home, true))
      throw new IOException();
    bin = Path.Combine(home, ".local/bin");
    command = Path.Combine(bin, "urd");
    target = Path.Combine(bin, ".urd-target");
    receipt = Path.Combine(bin, ".urd-setup");
  }

  internal static bool IsRegistered(string directory, string? home) {
    try {
      var setup = new UnixCommandSetup(home);
      return Path.TrimEndingDirectorySeparator(directory) == setup.bin && setup.CheckDirectories(create: false) &&
          setup.ReadReceipt() is { Removed: false } saved &&
          (Matches(setup.command, CommandRegistration.Shim) || Matches(setup.command, saved.LegacyShim));
    } catch (Exception failure) when (Expected(failure)) {
      return false;
    }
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
    if (repository is not null && (!Path.IsPathFullyQualified(repository) ||
        Path.GetDirectoryName(root) != Path.Combine(Path.GetFullPath(repository), "builds") ||
        !File.Exists(Path.Combine(repository, "source/Urd.slnx"))))
      throw new IOException();
  }

  internal static void Install() {
    try {
      CheckTarget(null);
      new UnixCommandSetup().Apply(remove: false, automatic: true);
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
        !ValidServer(saved.Server) || saved.Pending is not null && !ValidServer(saved.Pending))
      throw new IOException();
    return saved;
  }

  private static bool ValidServer(string path) => Path.IsPathFullyQualified(path) && !path.Any(char.IsControl) &&
      path.EndsWith("/app/Urd.Server", StringComparison.Ordinal);

  private static bool Matches(string path, ReadOnlySpan<byte> expected) {
    using var file = UnixCommandFiles.OpenRegularFile(path);
    if (!UnixCommandFiles.OwnedPath(path, false))
      throw new IOException();
    if (file.Length != expected.Length)
      return false;
    byte[] actual = new byte[expected.Length];
    file.ReadExactly(actual);
    return actual.AsSpan().SequenceEqual(expected);
  }

  private CommandRegistration Plan(string? previousStartup = null) {
    string[] path = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':');
    if (Path.Exists(command) || path.Any(entry => Path.Exists(Path.Combine(entry, "urd")) && !CommandSetup.IsAgentDirectory(entry)))
      throw new IOException();
    string? startup = path.Contains(bin) ? previousStartup : Path.GetFileName(Environment.GetEnvironmentVariable("SHELL")) switch {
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
    if (saved?.Removed == true && (automatic || remove && !saved.Installing))
      return;
    if (remove && saved is null)
      throw new IOException();
    bool repair = saved is { Removed: false } or { Installing: true };
    var registration = repair ? saved! : Plan(saved?.Startup);
    bool installed = Path.Exists(command);
    bool legacy = installed && !Matches(command, CommandRegistration.Shim);
    if (legacy && !Matches(command, registration.LegacyShim))
      throw new IOException();

    bool hasTarget = Path.Exists(target);
    if (hasTarget) {
      if (!repair)
        throw new IOException();
      registration = VerifyTarget(registration);
    }
    if (remove) {
      Remove(registration);
      return;
    }

    if (!installed && repair)
      _ = Plan();
    // Activation only changes the target. Don't re-edit user startup files on every launch.
    bool setup = !automatic || !repair || registration.Installing;
    var edit = setup ? CheckShell(registration, allowExisting: repair) : null;
    string server = automatic || !UnixCommandFiles.IsExecutable(registration.Server)
        ? Environment.ProcessPath! : registration.Server;
    bool switching = registration.Server != server;
    if (!repair || switching)
      Save(registration with { Installing = !repair || registration.Installing, Pending = switching ? server : null }, replace: saved is not null);
    if (!hasTarget || switching)
      Publish(target, Target(server), replace: hasTarget);
    if (!installed || legacy || !UnixCommandFiles.IsExecutable(command))
      Publish(command, CommandRegistration.Shim.ToArray(), replace: installed);
    if (edit is not null)
      Publish(edit.Path, edit.Updated, replace: !edit.Create, edit);
    if (!repair || switching || registration.Installing || registration.Pending is not null)
      Save(registration with { Server = server, Removed = false, Installing = false, Pending = null });
  }

  // A process may be interrupted between the atomic pointer replacement and the final receipt.
  private CommandRegistration VerifyTarget(CommandRegistration registration) {
    if (Matches(target, Target(registration.Server)))
      return registration;
    if (registration.Pending is { } pending && Matches(target, Target(pending)))
      return registration with { Server = pending };
    throw new IOException();
  }

  private void Remove(CommandRegistration registration) {
    var edit = CheckShell(registration, allowExisting: true, remove: true);
    // Persist the opt-out before unlinking anything; an interrupted remove is resumable.
    Save(registration with { Removed = true, Installing = true });
    if (edit is not null)
      Publish(edit.Path, edit.Updated, replace: true, edit);
    File.Delete(command);
    File.Delete(target);
    Save(registration with { Removed = true, Installing = false, Pending = null });
  }

  private static byte[] Target(string server) => Encoding.UTF8.GetBytes(server + "\n");

  private void Save(CommandRegistration registration, bool replace = true) =>
      Publish(receipt, JsonSerializer.SerializeToUtf8Bytes(registration), replace);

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
    if (Path.Exists(path) && !UnixCommandFiles.OwnedPath(path, false))
      throw new IOException();
    return path;
  }

  private sealed record ShellEdit(string Path, UnixFileMode Mode, byte[] Original, byte[] Updated, bool Create = false);

  private ShellEdit? CheckShell(CommandRegistration registration, bool allowExisting, bool remove = false) {
    if (registration.Startup is null)
      return null;
    string path = StartupPath(registration.Startup);
    if (!Path.Exists(path))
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
