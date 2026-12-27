using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Urd.Core.Tools;

internal static class WebBrowserInstall {
  // Progress report contract shared with consumers that surface first-use provisioning.
  internal const string DownloadStarted = "Downloading Chromium.";
  internal const string DownloadFinished = "Chromium is ready.";
  internal const string SetupFailed = "Chromium setup failed.";

  // The chat browser and web reader share one install. Other servers publish via atomic rename.
  private static readonly SemaphoreSlim installLock = new(1, 1);
  private static string? relativeExecutable;

  public static string DefaultCache => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
      "Urd", "browser");

  public static async Task<string> EnsureAsync(string cache, IProgress<string>? progress, CancellationToken cancellation) {
    await installLock.WaitAsync(cancellation);
    try {
      return await EnsureInstalledAsync(Path.GetFullPath(cache), progress, cancellation);
    } finally {
      installLock.Release();
    }
  }

  private static async Task<string> EnsureInstalledAsync(string cache, IProgress<string>? progress, CancellationToken cancellation) {
    string platform;
    string nodeDirectory;
    string nodeName;
    if (OperatingSystem.IsWindows()) {
      platform = "win64";
      nodeDirectory = "win32_x64";
      nodeName = "node.exe";
    } else if (OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.X64) {
      platform = "linux-x64";
      nodeDirectory = "linux-x64";
      nodeName = "node";
    } else if (OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64) {
      platform = "mac-arm64";
      nodeDirectory = "darwin-arm64";
      nodeName = "node";
    } else {
      throw new PlatformNotSupportedException("Chromium provisioning supports Windows, Linux x64 and macOS Apple Silicon.");
    }

    string driver = Path.Combine(AppContext.BaseDirectory, ".playwright");
    string package = Path.Combine(driver, "package");
    string node = Path.Combine(driver, "node", nodeDirectory, nodeName);
    if (!File.Exists(node) || !File.Exists(Path.Combine(package, "index.js")) || !File.Exists(Path.Combine(package, "cli.js")))
      throw new FileNotFoundException("Urd's packaged Playwright driver is missing. Reinstall or rebuild Urd.");

    string staging = Path.Combine(cache, $"install-{Guid.NewGuid():N}");
    string relative = relativeExecutable ??= await ResolveExecutableAsync(node, package, staging, cancellation);
    string browserDirectory = relative.Split(Path.DirectorySeparatorChar)[0];
    string revision = browserDirectory["chromium-".Length..];
    string final = Path.Combine(cache, $"playwright-{platform}-{revision}");
    string executable = Path.Combine(final, relative);
    if (Directory.Exists(final)) {
      if (File.Exists(executable))
        return executable;
      throw new IOException($"Managed Chromium cache is incomplete. Remove '{final}' and retry.");
    }

    Directory.CreateDirectory(cache);
    try {
      progress?.Report(DownloadStarted);
      await DownloadAsync(node, package, staging, cancellation);
      cancellation.ThrowIfCancellationRequested();
      if (!File.Exists(Path.Combine(staging, relative)))
        throw new IOException("Playwright did not install the pinned Chromium executable.");
      try {
        Directory.Move(staging, final);
      } catch (IOException) when (File.Exists(executable)) {
        // Another backend published the same build first.
      }
      progress?.Report(DownloadFinished);
      return executable;
    } finally {
      if (Directory.Exists(staging))
        Directory.Delete(staging, recursive: true);
    }
  }

  internal static string RelativeExecutable(string staging, string executable) {
    if (!Path.IsPathFullyQualified(executable))
      throw new IOException("Playwright returned an invalid Chromium executable path.");
    string relative = Path.GetRelativePath(staging, executable);
    string[] parts = relative.Split(Path.DirectorySeparatorChar);
    if (parts.Length < 2 || !parts[0].StartsWith("chromium-", StringComparison.Ordinal) ||
        parts[0].Length == "chromium-".Length ||
        parts[0]["chromium-".Length..].Any(c => !char.IsAsciiDigit(c)) ||
        parts.Any(part => part is ".." or "." or ""))
      throw new IOException("Playwright returned an invalid Chromium executable path.");
    return relative;
  }

  internal static async Task<string> ResolveExecutableAsync(string node, string package, string staging, CancellationToken cancellation) {
    var info = StartInfo(node, staging);
    info.ArgumentList.Add("-e");
    info.ArgumentList.Add("process.stdout.write(require(process.argv[1]).chromium.executablePath())");
    info.ArgumentList.Add(package);
    using Process process = Process.Start(info) ?? throw new IOException("Could not start the packaged Playwright driver.");
    Task<string> output = process.StandardOutput.ReadToEndAsync(cancellation);
    Task<string> errors = process.StandardError.ReadToEndAsync(cancellation);
    try {
      await WaitAsync(process, cancellation);
    } finally {
      await Task.WhenAll(output, errors);
    }
    if (process.ExitCode == 127 && OperatingSystem.IsLinux()) {
      if (LinuxBrowserDependencies.MissingLibrary(await errors) is { } library)
        throw new IOException($"The packaged Playwright driver could not start: {LinuxBrowserDependencies.MissingLibraryDiagnostic(library)}");
      throw new IOException($"The packaged Playwright driver '{node}' could not start (exit code 127).");
    }
    if (process.ExitCode != 0)
      throw new IOException($"The packaged Playwright driver could not locate Chromium (exit code {process.ExitCode}).");
    return RelativeExecutable(staging, await output);
  }

  private static ProcessStartInfo StartInfo(string node, string staging) {
    var info = new ProcessStartInfo(node) {
      UseShellExecute = false,
      CreateNoWindow = true,
      RedirectStandardOutput = true,
      RedirectStandardError = true
    };
    info.Environment["PLAYWRIGHT_BROWSERS_PATH"] = staging;
    info.Environment.Remove("PLAYWRIGHT_DOWNLOAD_HOST");
    info.Environment.Remove("PLAYWRIGHT_CHROMIUM_DOWNLOAD_HOST");
    info.Environment.Remove("PLAYWRIGHT_SKIP_BROWSER_DOWNLOAD");
    info.Environment["CI"] = "1";
    return info;
  }

  private static async Task DownloadAsync(string node, string package, string staging, CancellationToken cancellation) {
    var info = StartInfo(node, staging);
    foreach (string argument in new[] { Path.Combine(package, "cli.js"), "install", "chromium", "--no-shell" })
      info.ArgumentList.Add(argument);
    cancellation.ThrowIfCancellationRequested();
    using Process process = Process.Start(info) ?? throw new IOException("Could not start the Chromium installer.");
    Task output = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, CancellationToken.None);
    Task errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, CancellationToken.None);
    try {
      await WaitAsync(process, cancellation);
    } finally {
      await Task.WhenAll(output, errors);
    }
    if (process.ExitCode != 0)
      throw new IOException($"Playwright could not install Chromium (exit code {process.ExitCode}). Check the network and, on Linux, required system libraries.");
  }

  private static async Task WaitAsync(Process process, CancellationToken cancellation) {
    try {
      await process.WaitForExitAsync(cancellation);
    } catch (OperationCanceledException) {
      if (!process.HasExited) {
        try {
          process.Kill(entireProcessTree: true);
        } catch (InvalidOperationException) {
          // The installer exited before the kill arrived.
        }
      }
      await process.WaitForExitAsync(CancellationToken.None);
      throw;
    }
  }
}
