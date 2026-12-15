using System.Diagnostics;

namespace Urd.Server;

internal sealed class BuildRunner(string buildsRoot, string sourceRoot) : IAsyncDisposable {
  private const string StagedPrefix = "Staged private copy: ";
  private readonly Lock gate = new();
  private readonly string lockPath = Path.Combine(buildsRoot, ".urd-build-job.lock");
  private readonly CancellationTokenSource stopping = new();
  private BuildJobSnapshot job = BuildJobSnapshot.Idle;
  private BuildLog? log;
  private Task? work;
  private bool disposed;

  internal BuildJobSnapshot Snapshot() {
    lock (gate)
      return SnapshotLocked();
  }

  internal bool IsRunning() {
    lock (gate) {
      if (job.State == "running")
        return true;
      if (!File.Exists(lockPath))
        return false;
      try {
        using var lease = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        return false;
      } catch (FileNotFoundException) {
        return false;
      } catch (IOException) {
        return true;
      }
    }
  }

  internal bool TryStart(out BuildJobSnapshot snapshot) {
    lock (gate) {
      if (work is { IsCompleted: false } || disposed) {
        snapshot = SnapshotLocked();
        return false;
      }

      Directory.CreateDirectory(buildsRoot);
      FileStream? lease = TryAcquireLease();
      if (lease is null) {
        snapshot = SnapshotLocked();
        return false;
      }
      var output = new BuildLog(500, 128 * 1024);
      log = output;
      snapshot = job = new("running", DateTimeOffset.UtcNow, null, null, null, null, "");
      work = Task.Run(() => RunAsync(lease, output), CancellationToken.None);
      return true;
    }
  }

  internal FileStream? TryAcquireLease() {
    try {
      return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    } catch (IOException) {
      return null;
    }
  }

  private BuildJobSnapshot SnapshotLocked() => log is null ? job : job with { Log = log.Snapshot() };

  private async Task RunAsync(FileStream lease, BuildLog output) {
    int? exitCode = null;
    string? produced = null;
    string? error = null;
    try {
      var original = BuildCatalog.ListBuilds(buildsRoot).Select(entry => entry.BuildId).ToHashSet(StringComparer.Ordinal);
      using var process = Process.Start(CreateStartInfo()) ?? throw new InvalidOperationException("Could not start build.");
      Task<string?> stdout = DrainAsync(process.StandardOutput, output);
      Task<string?> stderr = DrainAsync(process.StandardError, output);
      await WaitForExitAsync(process, stopping.Token);
      string?[] markers = await Task.WhenAll(stdout, stderr);
      exitCode = process.ExitCode;
      if (exitCode == 0) {
        produced = FindProducedBuild(markers, original);
        if (produced is null)
          error = "The build did not produce a runnable copy.";
      } else {
        error = $"Build exited with code {exitCode}.";
      }
    } catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidOperationException
        or System.ComponentModel.Win32Exception) {
      error = failure.Message;
    } finally {
      lock (gate) {
        lease.Dispose();
        job = new(error is null ? "succeeded" : "failed", job.StartedAtUtc, DateTimeOffset.UtcNow, produced,
            exitCode, error, output.Snapshot());
        log = null;
      }
    }
  }

  private ProcessStartInfo CreateStartInfo() {
    bool windows = OperatingSystem.IsWindows();
    var start = new ProcessStartInfo(windows ? "cmd.exe" : "bash") {
      WorkingDirectory = sourceRoot,
      UseShellExecute = false,
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      CreateNoWindow = true
    };
    if (windows) {
      start.ArgumentList.Add("/d");
      start.ArgumentList.Add("/c");
    }
    start.ArgumentList.Add(windows ? @".\scripts\build.cmd" : "./scripts/build.sh");
    start.Environment["URD_BUILD_OUTPUT_ROOT"] = buildsRoot;
    RemoveHostEnvironment(start);
    return start;
  }

  internal static void RemoveHostEnvironment(ProcessStartInfo start) {
    foreach (string key in start.Environment.Keys.Where(key => key.StartsWith("URD_HOST_", StringComparison.Ordinal)).ToArray())
      start.Environment.Remove(key);
    start.Environment.Remove(SystemdProfileCredential.EnrollmentVariable);
  }

  internal static async Task WaitForExitAsync(Process process, CancellationToken stopping) {
    try {
      await process.WaitForExitAsync(stopping);
    } catch (OperationCanceledException) when (stopping.IsCancellationRequested) {
      try {
        process.Kill(entireProcessTree: true);
      } catch (InvalidOperationException) when (process.HasExited) {
        // It exited while the cancellation was being handled.
      }
      await process.WaitForExitAsync(CancellationToken.None);
    }
  }

  private static async Task<string?> DrainAsync(StreamReader reader, BuildLog output) {
    string? marker = null;
    while (await reader.ReadLineAsync() is { } line) {
      output.Add(line);
      if (line.StartsWith(StagedPrefix, StringComparison.Ordinal))
        marker = Path.GetFileName(line[StagedPrefix.Length..]);
    }
    return marker;
  }

  private string? FindProducedBuild(string?[] markers, HashSet<string> original) => markers.FirstOrDefault(id =>
      id is not null && !original.Contains(id) && BuildCatalog.ResolveBuildDirectory(buildsRoot, id) is not null)
      ?? BuildCatalog.ListBuilds(buildsRoot).FirstOrDefault(entry => !original.Contains(entry.BuildId))?.BuildId;

  public async ValueTask DisposeAsync() {
    Task? pending;
    lock (gate) {
      if (disposed)
        return;
      disposed = true;
      pending = work;
    }
    await stopping.CancelAsync();
    if (pending is not null)
      await pending;
    stopping.Dispose();
  }
}
