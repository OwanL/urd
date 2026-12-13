using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Urd.Server;

internal static class CheckoutCommand {
  internal static async Task<int> RunAsync(string[] args) {
    if (args is not (["test" or "build"] or ["test" or "build", "--source", _]) ||
        args.Length == 3 && (string.IsNullOrWhiteSpace(args[2]) || args[2].StartsWith("--", StringComparison.Ordinal))) {
      await Console.Error.WriteLineAsync("Usage: Urd.Server --cli test|build [--source <directory>]");
      return 2;
    }
    bool test = args[0] == "test";
    if (test && (!OperatingSystem.IsLinux() || RuntimeInformation.OSArchitecture != Architecture.X64)) {
      await Console.Error.WriteLineAsync("Urd tests require Linux x64.");
      return 2;
    }
    try {
      string? root = FindRoot(Environment.CurrentDirectory, args.Length == 3 ? args[2] : null);
      if (root is null) {
        await Console.Error.WriteLineAsync("No complete Urd checkout found. Specify --source <directory>.");
        return 2;
      }
      return await RunWrapperAsync(root, test);
    } catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException
        or InvalidOperationException or System.ComponentModel.Win32Exception) {
      await Console.Error.WriteLineAsync(failure.Message);
      return 1;
    }
  }

  internal static string? FindRoot(string cwd, string? source) {
    for (var directory = new DirectoryInfo(source is null ? cwd : Path.GetFullPath(source, cwd));
        directory is not null; directory = directory.Parent) {
      string root = directory.FullName;
      bool Has(string name) => File.Exists(Path.Combine(root, name));
      if (Has("source/Urd.slnx") && Has("source/ui/package.json") && Has("Build.sh") && Has("Build.cmd") && Has("scripts/test.sh"))
        return root;
      // A broken inner checkout or a different repository is not permission to run a parent's scripts.
      if (source is not null || Path.Exists(Path.Combine(root, ".git")) || Has("source/Urd.slnx") || Has("Build.sh") || Has("Build.cmd"))
        break;
    }
    return null;
  }

  private static async Task<int> RunWrapperAsync(string root, bool test) {
    bool windows = OperatingSystem.IsWindows();
    if (windows && root.StartsWith(@"\\", StringComparison.Ordinal))
      throw new ArgumentException("Build.cmd requires a local checkout drive.");
    var start = new ProcessStartInfo(windows ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/bash") {
      WorkingDirectory = root,
      UseShellExecute = false
    };
    if (windows) {
      start.ArgumentList.Add("/d");
      start.ArgumentList.Add("/c");
      start.ArgumentList.Add(@".\Build.cmd");
    } else {
      start.ArgumentList.Add(test ? "./scripts/test.sh" : "./Build.sh");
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
