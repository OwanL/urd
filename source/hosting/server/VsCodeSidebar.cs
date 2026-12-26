using System.Security.Cryptography;
using System.Text.Json;

namespace Urd.Server;

// Hands the current copy to the editor only on an explicit desktop action.
internal sealed class VsCodeSidebar(string root, string extension, string directory) {
  private int opening;

  internal static VsCodeSidebar? ForLinuxDesktop(ServerOptions options) {
    if (!OperatingSystem.IsLinux() || !options.Portable || !HasDisplay()) return null;
    string? profile = ProfileCommand.DefaultRoot(Environment.GetEnvironmentVariable("HOME"),
        Environment.GetEnvironmentVariable("XDG_DATA_HOME"));
    return profile is null ? null : ForLinuxCopy(AppContext.BaseDirectory, options.DataRoot, profile);
  }

  private static bool HasDisplay() => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) ||
      !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY"));

  internal static VsCodeSidebar? ForLinuxCopy(string runtime, string dataRoot, string profile) {
    if (!ProfileChannel.SameDirectory(dataRoot, profile)) return null;
    var app = new DirectoryInfo(runtime);
    if (app.Name != "app" || app.Parent is null) return null;
    string root = app.Parent.FullName;
    string extension = Path.Combine(runtime, "vscode", "urd.vsix");
    return File.Exists(Path.Combine(root, "Start.sh")) && File.Exists(extension)
        ? new(root, extension, Path.Combine(Path.GetDirectoryName(profile)!, "vscode")) : null;
  }

  internal static VsCodeSidebar? ForCopy(string runtime, string dataRoot) => ForCopy(runtime, dataRoot,
      Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

  internal static VsCodeSidebar? ForCopy(string runtime, string dataRoot, string localApplicationData) {
    if (string.IsNullOrWhiteSpace(localApplicationData) || !Path.IsPathFullyQualified(localApplicationData)) return null;
    string normalProfile = Path.TrimEndingDirectorySeparator(Path.GetFullPath(
        Path.Combine(localApplicationData, "Urd", "profile")));
    string selectedProfile = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataRoot));
    if (!selectedProfile.Equals(normalProfile, StringComparison.OrdinalIgnoreCase)) return null;

    runtime = Path.TrimEndingDirectorySeparator(Path.GetFullPath(runtime));
    var app = new DirectoryInfo(runtime);
    if (!app.Name.Equals("app", StringComparison.OrdinalIgnoreCase) || app.Parent is null) return null;
    DirectoryInfo root = app.Parent;
    if (!File.Exists(Path.Combine(root.FullName, "Start.exe")) &&
        root.Name.Equals("custom", StringComparison.OrdinalIgnoreCase) && root.Parent is not null)
      root = root.Parent;
    string extension = Path.Combine(runtime, "vscode", "urd.vsix");
    return File.Exists(Path.Combine(root.FullName, "Start.exe")) && File.Exists(extension)
        ? new(root.FullName, extension, Path.Combine(localApplicationData, "Urd", "vscode")) : null;
  }

  internal Task OpenAsync(CancellationToken cancellation, Uri? origin = null) =>
      OpenAsync(VsCodeCli.Find().RunAsync, cancellation, origin);

  internal async Task OpenAsync(Func<string[], CancellationToken, Task<string>> run, CancellationToken cancellation,
      Uri? origin = null) {
    if (Interlocked.Exchange(ref opening, 1) != 0)
      throw new InvalidOperationException("Already opening VS Code. Check the editor.");
    try {
      await EnsureExtension(run, origin is not null, cancellation);

      cancellation.ThrowIfCancellationRequested();
      string token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
      string handoff = origin is null
          ? JsonSerializer.Serialize(new { token, root })
          : JsonSerializer.Serialize(new { token, root, origin = origin.GetLeftPart(UriPartial.Authority) });
      await WriteHandoff(handoff, cancellation);
      await run(["--open-url", "--", $"vscode://urd.urd/open?{token}"], cancellation);
    } finally {
      Volatile.Write(ref opening, 0);
    }
  }

  // The Windows tray passes only the copy. Linux needs an extension that accepts a running origin.
  private async Task EnsureExtension(Func<string[], CancellationToken, Task<string>> run, bool needsOrigin,
      CancellationToken cancellation) {
    string[] list = needsOrigin ? ["--list-extensions", "--show-versions"] : ["--list-extensions"];
    string installed = await run(list, cancellation);
    string[]? current = installed.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(line => line.Split('@', 2)).FirstOrDefault(parts => parts[0].Equals("urd.urd", StringComparison.OrdinalIgnoreCase));
    if (current is null)
      await run(["--install-extension", extension], cancellation);
    else if (needsOrigin && (!Version.TryParse(current.ElementAtOrDefault(1), out var version) || version < new Version(0, 1, 1)))
      throw new InvalidOperationException("Update Urd in VS Code with Extensions: Install from VSIX… and select app/vscode/urd.vsix.");
  }

  private async Task WriteHandoff(string handoff, CancellationToken cancellation) {
    string staging = Path.Combine(directory, Path.GetRandomFileName());
    var options = new FileStreamOptions { Access = FileAccess.Write, Mode = FileMode.CreateNew };
    if (OperatingSystem.IsWindows()) {
      Directory.CreateDirectory(directory);
    } else {
      Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
      options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    }
    try {
      await using (var writer = new StreamWriter(staging, options))
        await writer.WriteAsync(handoff.AsMemory(), cancellation);
      File.Move(staging, Path.Combine(directory, "open.json"), overwrite: true);
    } finally {
      File.Delete(staging);
    }
  }
}
