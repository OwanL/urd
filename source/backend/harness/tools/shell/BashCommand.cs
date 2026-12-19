using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text.Json;

namespace Urd.Core.Tools;

// Runs one finite shell call; a completed shell may leave servers owned by the chat.
internal sealed class BashCommand(IChatProcesses processes, IReadOnlyDictionary<string, string> environment,
    TimeProvider? clock = null) {
  internal const int DefaultTimeoutSeconds = 120;
  internal const int MaximumTimeoutSeconds = 3600;

  internal async Task<ToolOutput> RunAsync(JsonElement arguments, ToolContext context, CancellationToken cancellation) {
    cancellation.ThrowIfCancellationRequested();
    var elapsed = Stopwatch.StartNew();
    var output = new BashOutput();
    Exception? executionFailure = null;
    ToolOutput? result = null;
    try {
      result = await RunCallAsync(arguments, context, output, elapsed, cancellation).ConfigureAwait(false);
    } catch (Exception failure) {
      executionFailure = failure;
    }
    try {
      output.Dispose();
    } catch (Exception cleanup) {
      throw CleanupFailure("Bash output cleanup failed.", executionFailure, cleanup);
    }
    if (executionFailure is not null)
      ExceptionDispatchInfo.Capture(executionFailure).Throw();
    return result!;
  }

  private async Task<ToolOutput> RunCallAsync(JsonElement arguments, ToolContext context,
      BashOutput output, Stopwatch elapsed, CancellationToken cancellation) {
    try {
      string command = ToolArguments.RequireString(arguments, "command");
      double timeoutSeconds = TimeoutSeconds(arguments);
      string directory = WorkingDirectory(arguments, context.WorkingDirectory);
      cancellation.ThrowIfCancellationRequested();
      (int? exitCode, bool timedOut, bool stopConfirmed) = await RunShellAsync(command, directory,
          timeoutSeconds, output.Append, cancellation).ConfigureAwait(false);
      output.Finish();
      return output.Result(elapsed.ElapsedMilliseconds, exitCode, timedOut, timeoutSeconds, processes.Executable,
          processMayStillBeRunning: timedOut && !stopConfirmed);
    } catch (OperationCanceledException) when (cancellation.IsCancellationRequested) {
      throw;
    } catch (Exception failure) when (failure is ArgumentException or InvalidOperationException or KeyNotFoundException
        or IOException or UnauthorizedAccessException or Win32Exception or NotSupportedException) {
      return output.Failure(failure, elapsed.ElapsedMilliseconds, processes.Executable);
    }
  }

  private async Task<(int? ExitCode, bool TimedOut, bool StopConfirmed)> RunShellAsync(string command, string directory,
      double timeoutSeconds, Action<ReadOnlyMemory<byte>> receiveOutput, CancellationToken cancellation) {
    IShellProcess shell;
    try {
      shell = processes.StartBash(command, directory, environment, receiveOutput);
    } catch (AggregateException failure) {
      throw new ToolCleanupException("Bash launch cleanup failed.", failure);
    }
    Exception? executionFailure = null;
    (int? ExitCode, bool TimedOut, bool StopConfirmed) result = default;
    try {
      result = await WaitForShellAsync(shell, timeoutSeconds, cancellation).ConfigureAwait(false);
    } catch (Exception failure) {
      executionFailure = failure;
    }
    // Explicit cancellation also joins cleanup with an uncancelled wait before it can propagate.
    try {
      await shell.DisposeAsync().ConfigureAwait(false);
    } catch (Exception cleanup) {
      throw CleanupFailure("Bash process cleanup failed.", executionFailure, cleanup);
    }
    if (executionFailure is not null)
      ExceptionDispatchInfo.Capture(executionFailure).Throw();
    return result;
  }

  private static ToolCleanupException CleanupFailure(string message, Exception? execution, Exception cleanup) =>
      new(message, execution is null ? cleanup : new AggregateException(execution, cleanup));

  private async Task<(int? ExitCode, bool TimedOut, bool StopConfirmed)> WaitForShellAsync(IShellProcess shell,
      double timeoutSeconds, CancellationToken cancellation) {
    Task<int?> exit = shell.WaitForExitAsync();
    int? exitCode;
    try {
      exitCode = await exit.WaitAsync(TimeSpan.FromSeconds(timeoutSeconds), clock ?? TimeProvider.System, cancellation)
          .ConfigureAwait(false);
    } catch (TimeoutException) {
      bool stopConfirmed = await shell.CancelAsync().ConfigureAwait(false);
      return (await exit.ConfigureAwait(false), true, stopConfirmed);
    }
    cancellation.ThrowIfCancellationRequested();
    shell.KeepBackgroundProcesses();
    return (exitCode, false, true);
  }

  private static string WorkingDirectory(JsonElement arguments, string savedDirectory) {
    if (!arguments.TryGetProperty("workdir", out _))
      return savedDirectory;

    string workdir = ToolArguments.RequireString(arguments, "workdir");
    string directory;
    try {
      directory = ToolPaths.ResolveLexically(workdir, savedDirectory);
    } catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) {
      throw new ArgumentException("workdir must be a valid, nonempty directory path.", error);
    }
    if (!Directory.Exists(directory))
      throw new DirectoryNotFoundException($"workdir is not an accessible directory: {directory}");
    return directory;
  }

  private static double TimeoutSeconds(JsonElement arguments) {
    // Calls issued before the rename used timeout, also in seconds.
    if (arguments.TryGetProperty("timeout", out JsonElement value)) {
      if (arguments.TryGetProperty("timeoutSeconds", out _))
        throw new ArgumentException("Supply only timeoutSeconds, not both timeout and timeoutSeconds.");
    } else if (!arguments.TryGetProperty("timeoutSeconds", out value)) {
      return DefaultTimeoutSeconds;
    }

    if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out double seconds)
        || !double.IsFinite(seconds) || seconds <= 0)
      throw new ArgumentException("timeoutSeconds must be a finite positive number of seconds.");
    if (seconds <= MaximumTimeoutSeconds)
      return seconds;

    string hint = seconds <= MaximumTimeoutSeconds * 1000
        ? string.Create(CultureInfo.InvariantCulture, $"Did you mean {seconds / 1000} seconds ({seconds} milliseconds)?")
        : "Use seconds, not milliseconds.";
    throw new ArgumentException($"timeoutSeconds cannot exceed {MaximumTimeoutSeconds} seconds. {hint}");
  }
}
