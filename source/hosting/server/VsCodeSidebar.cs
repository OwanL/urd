using System.Security.Cryptography;
using System.Text.Json;

namespace Urd.Server;

// Hands one launcher-backed copy to the editor; never installs or selects another Urd backend.
internal sealed class VsCodeSidebar(string root, string extension) {
  internal static VsCodeSidebar? ForCopy(string dataRoot, string runtime) {
    var data = new DirectoryInfo(dataRoot);
    if (data.Parent is null || !data.Name.Equals("data", StringComparison.OrdinalIgnoreCase)) return null;
    string root = data.Parent.FullName;
    runtime = Path.TrimEndingDirectorySeparator(Path.GetFullPath(runtime));
    if (!runtime.Equals(Path.Combine(root, "app"), StringComparison.OrdinalIgnoreCase) &&
        !runtime.Equals(Path.Combine(root, "custom", "app"), StringComparison.OrdinalIgnoreCase)) return null;
    string extension = Path.Combine(runtime, "vscode", "urd.vsix");
    return File.Exists(Path.Combine(root, "Start.exe")) && File.Exists(extension) ? new(root, extension) : null;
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
