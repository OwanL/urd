using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Urd.Server;

// Executables belong in user-owned state, never in an arbitrary --data-root. The
// profile carries only a matching nonce, revoked by a non-participating launch.
internal sealed record ProfileLaunch(string? Launcher, string[] Arguments,
    bool DefaultProfile, string Id, int ServerPid) {
  private const string HostLaunch = "URD_HOST_LAUNCH";
  private const string LaunchId = "URD_LAUNCH_ID";
  private const string ExpectedLaunch = "URD_EXPECTED_LAUNCH";

  // The CLI must release the leases before starting us. Check again under
  // the host lease so a delayed start cannot replace a newer selection.
  internal static void CheckPredecessor(string root) {
    string? expected = Environment.GetEnvironmentVariable(ExpectedLaunch);
    Environment.SetEnvironmentVariable(ExpectedLaunch, null);
    if (expected is not null)
      RequireLaunch(root, expected);
  }

  internal static void RequireLaunch(string root, string expected) {
    if (ReadFile(Marker(root)).Split(':')[0] != expected)
      throw new IOException("The selected launch changed before startup.");
  }

  internal static void PrepareChild(ProcessStartInfo child, BuildHostOptions options) {
    if (options.Standalone) {
      child.Environment.TryGetValue("URD_PORTABLE_START", out string? intent);
      var launch = new ProfileLaunch(null, Environment.GetCommandLineArgs()[1..],
          intent == "host", "", 0);
      child.Environment[HostLaunch] = JsonSerializer.Serialize(launch);
    } else {
      child.Environment.Remove(HostLaunch);
    }
  }

  internal static ProfileLaunch? Begin(ServerOptions options) {
    string? host = Environment.GetEnvironmentVariable(HostLaunch);
    string? id = Environment.GetEnvironmentVariable(LaunchId);
    Environment.SetEnvironmentVariable(HostLaunch, null);
    Environment.SetEnvironmentVariable(LaunchId, null);
    if (!Guid.TryParseExact(id, "N", out _))
      id = Guid.NewGuid().ToString("N");
    if (host is not null && Environment.GetEnvironmentVariable(BuildHostProtocol.Generation) is not null &&
        JsonSerializer.Deserialize<ProfileLaunch>(host) is { Launcher: null, Arguments: ["--host", ..] } launch)
      return launch with { Id = id, ServerPid = Environment.ProcessId };
    if (options.Portable) {
      CheckPredecessor(options.DataRoot);
      CheckRecovery(options.DataRoot);
    }
    if (options.Portable && StandaloneLaunch.Allowed()) {
      string directory = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
      string launcher = Path.Combine(directory, OperatingSystem.IsWindows() ? "Start.exe" : "Start.sh");
      string[] args = ["--no-open", "--data-root", options.DataRoot];
      if (OperatingSystem.IsWindows() && !options.ShowTray)
        args = [.. args, "--no-tray"];
      return new(launcher, args, Environment.GetEnvironmentVariable("URD_PORTABLE_START") is not null,
          id, Environment.ProcessId);
    }
    Revoke(options.DataRoot);
    return null;
  }

  internal static void CheckRecovery(string root, string? home = null) {
    string state = Path.Combine(root, "host-state.json");
    if (File.Exists(Marker(root)) && File.Exists(Binding(root, home)) && Read(root, home) is { Launcher: null } hosted)
      state = BuildHostOptions.Parse(hosted.Arguments).StatePath;
    if (File.Exists(state) && new BuildHostStateStore(state).Read().ActiveTrial is not null)
      throw new InvalidOperationException("Start the build host to recover the interrupted trial first.");
  }

  private static string Marker(string root) => Path.Combine(root, ".urd-launch-id");

  internal static void Revoke(string root) => File.Delete(Marker(root));

  private static string Binding(string root, string? home) {
    home ??= OperatingSystem.IsWindows() ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
        : Environment.GetEnvironmentVariable("HOME");
    if (home is null || !Path.IsPathFullyQualified(home))
      throw new IOException("No absolute user directory.");
    string directory = Path.Combine(home, OperatingSystem.IsWindows() ? "Urd" : ".local/share/urd", "launches");
    string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    string key = OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;
    return Path.Combine(directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".json");
  }

  // The binding itself is atomically replaced during publication. Lock a stable
  // sibling instead, so CLI callers never hold a lease the child needs.
  internal static async Task<FileStream?> LockStartAsync(string root, CancellationToken cancellation) {
    string binding = Binding(root, null);
    if (!File.Exists(binding))
      return null;
    string path = Path.ChangeExtension(binding, ".lock");
    while (true) {
      try {
        return ProfileLease.Acquire(path);
      } catch (IOException) when (File.Exists(path)) {
        await Task.Delay(100, cancellation);
      }
    }
  }

  internal void Save(string root, string? home = null) {
    string binding = Binding(root, home);
    Directory.CreateDirectory(Path.GetDirectoryName(binding)!);
    Replace(binding, JsonSerializer.Serialize(this));
    Replace(Marker(root), Id);
  }

  // The CLI uses this marker as readiness, so retarget the command before publishing it.
  internal void Publish(string root, Action? setup, string? home = null) {
    setup?.Invoke();
    Save(root, home);
  }

  private static void Replace(string path, string text) {
    string temporary = path + "." + Guid.NewGuid().ToString("N");
    try {
      using (var writer = new StreamWriter(new FileStream(temporary, FileMode.CreateNew, FileAccess.Write)))
        writer.Write(text);
      File.Move(temporary, path, overwrite: true);
    } finally {
      File.Delete(temporary);
    }
  }

  private static string ReadFile(string path) {
    using var file = OperatingSystem.IsWindows() ? WindowsProfileLease.OpenRegularFile(path) : UnixCommandFiles.OpenRegularFile(path);
    if (file.Length > 64 * 1024)
      throw new IOException();
    using var reader = new StreamReader(file);
    return reader.ReadToEnd();
  }

  internal static ProfileLaunch Read(string root, string? home = null) {
    var launch = JsonSerializer.Deserialize<ProfileLaunch>(ReadFile(Binding(root, home)));
    if (launch is null || !Guid.TryParseExact(launch.Id, "N", out _) ||
        launch.Arguments is not { Length: > 0 } || launch.Launcher is not null && !Path.IsPathFullyQualified(launch.Launcher))
      throw new IOException();
    RequireLaunch(root, launch.Id);
    return launch;
  }

  internal void Drained(string root, string stop) => Replace(Marker(root), $"{Id}:{stop}");
  internal bool DrainedSuccessfully(string root, string stop) => ReadFile(Marker(root)) == $"{Id}:{stop}";

  internal static bool Published(string root, string id) => ReadFile(Marker(root)) == id;

  // A kept switch changes the supervisor on the next launch too. Never boot a
  // staged candidate just because it is newer, or if the selected build is gone.
  internal static string Supervisor(BuildHostOptions options) {
    if (!File.Exists(options.StatePath) || new BuildHostStateStore(options.StatePath).Read().CurrentBuildId is not { } id ||
        BuildCatalog.ResolveBuildDirectory(options.BuildsRoot, id) is not { } directory)
      throw new IOException();
    return BuildCatalog.ResolveServerExecutable(directory) ?? throw new IOException();
  }

  internal ProcessStartInfo StartInfo(string root, string id) {
    string executable = Launcher ?? Supervisor(BuildHostOptions.Parse(Arguments));
    if (!File.Exists(executable) || !OperatingSystem.IsWindows() && !UnixCommandFiles.IsExecutable(executable))
      throw new IOException();
    if (Launcher is not null) {
      string? server = BuildCatalog.ResolveServerExecutable(Path.GetDirectoryName(Launcher)!);
      if (server is null || !OperatingSystem.IsWindows() && !UnixCommandFiles.IsExecutable(server))
        throw new IOException();
    }
    var start = new ProcessStartInfo(executable) { WorkingDirectory = Path.GetDirectoryName(executable)!,
        UseShellExecute = false, CreateNoWindow = true };
    if (!OperatingSystem.IsWindows()) {
      // The server outlives the invoking terminal or agent's captured pipes.
      start.FileName = "/bin/sh";
      foreach (string argument in new[] { "-c", "exec \"$@\" </dev/null >/dev/null 2>&1", "urd", executable })
        start.ArgumentList.Add(argument);
    }
    foreach (string argument in Arguments)
      start.ArgumentList.Add(argument);
    start.Environment[LaunchId] = id;
    start.Environment[ExpectedLaunch] = Id;
    string intent = Launcher is null ? "host" : "restart";
    string? current = ProfileCommand.DefaultRoot(Environment.GetEnvironmentVariable("HOME"), Environment.GetEnvironmentVariable("XDG_DATA_HOME"));
    start.Environment["URD_PORTABLE_START"] = DefaultProfile && current is not null && ProfileChannel.SameDirectory(root, current) ? intent : null;
    return start;
  }
}
