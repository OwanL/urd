using System.Security.Cryptography;
using System.Text.Json;

namespace Urd.Server;

// Hands one launcher-backed copy to the editor; never installs or selects another Urd backend.
internal sealed class VsCodeSidebar(string root, string extension) {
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
        ? new(root.FullName, extension) : null;
  }

  internal Task OpenAsync(CancellationToken cancellation) {
    string? local = Environment.GetEnvironmentVariable("LOCALAPPDATA");
    if (local is null || !Path.IsPathFullyQualified(local)) throw new InvalidOperationException("LOCALAPPDATA is unavailable.");
    return OpenAsync(local, VsCodeCli.Find().RunAsync, cancellation);
  }

  internal async Task OpenAsync(string local, Func<string[], CancellationToken, Task<string>> run, CancellationToken cancellation) {
    string installed = await run(["--list-extensions"], cancellation);
    if (!installed.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Contains("urd.urd", StringComparer.OrdinalIgnoreCase))
      await run(["--install-extension", extension], cancellation);

    cancellation.ThrowIfCancellationRequested();
    string token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
    string directory = Directory.CreateDirectory(Path.Combine(local, "Urd", "vscode")).FullName;
    string staging = Path.Combine(directory, Path.GetRandomFileName());
    try {
      await File.WriteAllBytesAsync(staging, JsonSerializer.SerializeToUtf8Bytes(new { token, root }), cancellation);
      File.Move(staging, Path.Combine(directory, "open.json"), overwrite: true);
    } finally {
      File.Delete(staging);
    }
    await run(["--open-url", "--", $"vscode://urd.urd/open?{token}"], cancellation);
  }
}
