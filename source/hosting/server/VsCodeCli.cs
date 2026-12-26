using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Urd.Server;

// Runs the installed stable desktop CLI, never a workspace's `code` script.
internal sealed partial class VsCodeCli(string executable, string? script = null) {
  internal static VsCodeCli Find() {
    if (OperatingSystem.IsLinux()) {
      // Use the distribution's installed launcher, not a workspace or user PATH entry.
      string[] launchers = ["/usr/share/code/bin/code", "/snap/bin/code", "/var/lib/snapd/snap/bin/code"];
      if (launchers.FirstOrDefault(File.Exists) is string path) return new(path);
      throw new InvalidOperationException("Install stable desktop VS Code (.deb, .rpm or Snap), then try again.");
    }
    string[] locations = [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
      Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)];
    foreach (string location in locations.Where(Path.IsPathFullyQualified)) {
      VsCodeCli? cli = FromDirectory(Path.Combine(location, "Microsoft VS Code"));
      if (cli is not null) return cli;
    }
    throw new InvalidOperationException("Install stable desktop VS Code, then try again.");
  }

  internal static VsCodeCli? FromDirectory(string directory) {
    string executable = Path.Combine(directory, "Code.exe");
    string wrapper = Path.Combine(directory, "bin", "code.cmd");
    if (!File.Exists(executable) || !File.Exists(wrapper)) return null;
    // Newer installations retain multiple payloads. Read the shipped wrapper only to
    // identify its active CLI; don't execute it or pick an arbitrary version directory.
    foreach (string line in File.ReadLines(wrapper)) {
      var match = CliInvocation().Match(line.Trim());
      if (!match.Success) continue;
      string script = Path.Combine(directory, match.Groups[1].Value);
      if (File.Exists(script)) return new(executable, script);
    }
    return null;
  }

  [GeneratedRegex("^\"%~dp0\\.\\.\\\\Code\\.exe\"\\s+\"%~dp0\\.\\.\\\\((?:[a-fA-F0-9]{8,40}\\\\)?resources\\\\app\\\\out\\\\cli\\.js)\"\\s+%\\*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
  private static partial Regex CliInvocation();

  internal async Task<string> RunAsync(string[] arguments, CancellationToken cancellation) {
    var start = new ProcessStartInfo(executable) {
      WorkingDirectory = Path.GetDirectoryName(executable)!, UseShellExecute = false, CreateNoWindow = true,
      RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true
    };
    foreach (string key in start.Environment.Keys.Where(IsEditorVariable).ToArray()) start.Environment.Remove(key);
    if (script is not null) {
      start.Environment["ELECTRON_RUN_AS_NODE"] = "1";
      start.ArgumentList.Add(script);
    } else {
      // The packaged Linux wrapper invokes standard system utilities by name.
      start.Environment["PATH"] = "/usr/bin:/bin";
    }
    foreach (string argument in arguments) start.ArgumentList.Add(argument);
    using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start VS Code.");
    process.StandardInput.Close();
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
    deadline.CancelAfter(TimeSpan.FromSeconds(60));
    try {
      Task<string> output = process.StandardOutput.ReadToEndAsync(deadline.Token);
      Task<string> errors = process.StandardError.ReadToEndAsync(deadline.Token);
      await Task.WhenAll(output, errors, process.WaitForExitAsync(deadline.Token));
      if (process.ExitCode != 0)
        throw new InvalidOperationException("VS Code rejected the request. Check the editor, then retry.");
      return await output;
    } catch (OperationCanceledException) {
      if (!process.HasExited) process.Kill(); // Never kill an editor the CLI opened.
      cancellation.ThrowIfCancellationRequested();
      throw new TimeoutException("VS Code did not respond. Check the editor, then retry.");
    }
  }

  private static bool IsEditorVariable(string key) => key.StartsWith("VSCODE_", StringComparison.OrdinalIgnoreCase) ||
      key.StartsWith("ELECTRON_", StringComparison.OrdinalIgnoreCase) || key.Equals("NODE_OPTIONS", StringComparison.OrdinalIgnoreCase) ||
      key.Equals("NODE_PATH", StringComparison.OrdinalIgnoreCase);
}
