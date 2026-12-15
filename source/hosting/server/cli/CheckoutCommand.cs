using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Urd.Server;

internal static class CheckoutCommand {
  internal static async Task<int> RunAsync(string[] args) {
    if (!TryParse(args, out string? source, out string? target)) {
      await Console.Error.WriteLineAsync("Usage: urd test|build [--source <directory>] or urd package [--source <directory>] [--target <rid>]");
      return 2;
    }
    bool test = args[0] == "test";
    if (test && (!OperatingSystem.IsLinux() || RuntimeInformation.OSArchitecture != Architecture.X64)) {
      await Console.Error.WriteLineAsync("Urd tests require Linux x64.");
      return 2;
    }
    try {
      string? root = FindRoot(Environment.CurrentDirectory, source);
      if (root is null) {
        await Console.Error.WriteLineAsync("No complete Urd checkout found. Specify --source <directory>.");
        return 2;
      }
      return await RunWrapperAsync(root, args[0], target);
    } catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException
        or InvalidOperationException or System.ComponentModel.Win32Exception) {
      await Console.Error.WriteLineAsync(failure.Message);
      return 1;
    }
  }

  private static bool TryParse(string[] args, out string? source, out string? target) {
    source = target = null;
    if (args is not ["test" or "build" or "package", ..] || args.Length % 2 == 0)
      return false;
    for (int i = 1; i < args.Length; i += 2) {
      string value = args[i + 1];
      if (args[i] == "--source" && source is null && !string.IsNullOrWhiteSpace(value) && !value.StartsWith("--", StringComparison.Ordinal))
        source = value;
      else if (args[i] == "--target" && args[0] == "package" && target is null && value is "win-x64" or "linux-x64" or "osx-arm64")
        target = value;
      else
        return false;
    }
    return true;
  }

  internal static string? FindRoot(string cwd, string? source) {
    for (var directory = new DirectoryInfo(source is null ? cwd : Path.GetFullPath(source, cwd));
        directory is not null; directory = directory.Parent) {
      string root = directory.FullName;
      bool Has(string name) => File.Exists(Path.Combine(root, name));
      if (Has("source/Urd.slnx") && Has("source/ui/package.json") && Has("scripts/build.sh") && Has("scripts/build.cmd") &&
          Has("scripts/test.sh") && Has("scripts/package.sh") && Has("scripts/package.ps1"))
        return root;
      // A broken inner checkout or a different repository is not permission to run a parent's scripts.
      if (source is not null || Path.Exists(Path.Combine(root, ".git")) || Has("source/Urd.slnx") || Has("scripts/build.sh") || Has("scripts/build.cmd"))
        break;
    }
    return null;
  }

  private static async Task<int> RunWrapperAsync(string root, string command, string? target) {
    bool windows = OperatingSystem.IsWindows();
    if (windows && root.StartsWith(@"\\", StringComparison.Ordinal))
      throw new ArgumentException("Checkout scripts require a local checkout drive.");
    string interpreter = command == "package" ? @"WindowsPowerShell\v1.0\powershell.exe" : "cmd.exe";
    var start = new ProcessStartInfo(windows ? Path.Combine(Environment.SystemDirectory, interpreter) : "/bin/bash") {
      WorkingDirectory = root,
      UseShellExecute = false
    };
    if (!windows) {
      start.ArgumentList.Add($"./scripts/{command}.sh");
    } else if (command == "package") {
      foreach (string option in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", @".\scripts\package.ps1" })
        start.ArgumentList.Add(option);
    } else {
      start.ArgumentList.Add("/d");
      start.ArgumentList.Add("/c");
      start.ArgumentList.Add(@".\scripts\build.cmd");
    }
    if (target is not null) {
      start.ArgumentList.Add("--target");
      start.ArgumentList.Add(target);
    }
    BuildRunner.RemoveHostEnvironment(start);
    start.Environment.Remove("URD_BUILD_OUTPUT_ROOT");

    using var stopping = new CancellationTokenSource();
    int interrupted = 0;
    void Interrupt(object? sender, ConsoleCancelEventArgs args) {
      args.Cancel = true;
      Interlocked.CompareExchange(ref interrupted, 130, 0);
      stopping.Cancel();
    }
    using var terminate = windows ? null : PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => {
      context.Cancel = true;
      Interlocked.CompareExchange(ref interrupted, 143, 0);
      stopping.Cancel();
    });
    Console.CancelKeyPress += Interrupt;
    try {
      using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start checkout script.");
      await BuildRunner.WaitForExitAsync(child, stopping.Token);
      return stopping.IsCancellationRequested ? interrupted : child.ExitCode;
    } finally {
      Console.CancelKeyPress -= Interrupt;
    }
  }
}
