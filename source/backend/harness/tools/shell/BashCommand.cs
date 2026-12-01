using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.Json;

namespace Urd.Core.Tools;

// Runs one finite shell call; a completed shell may leave servers owned by the chat.
internal sealed class BashCommand(IChatProcesses processes, IReadOnlyDictionary<string, string> environment,
    TimeProvider? clock = null) {
  internal const int DefaultTimeoutSeconds = 120;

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
      long lastProgressMs = -100;
      void ReceiveOutput(ReadOnlyMemory<byte> bytes) {
        output.Append(bytes);
        long now = elapsed.ElapsedMilliseconds;
        if (now - lastProgressMs < 100 || cancellation.IsCancellationRequested)
          return;
        lastProgressMs = now;
        context.ReportProgress(new ToolOutput(output.Preview(), [], JsonSerializer.SerializeToElement(new {
          durationMs = now, running = true
        })));
      }
      cancellation.ThrowIfCancellationRequested();
      (int? exitCode, bool timedOut) = await RunShellAsync(command, context.WorkingDirectory,
          timeoutSeconds, ReceiveOutput, cancellation).ConfigureAwait(false);
      output.Finish();
      return output.Result(elapsed.ElapsedMilliseconds, exitCode, timedOut, timeoutSeconds, processes.Executable);
    } catch (OperationCanceledException) when (cancellation.IsCancellationRequested) {
      throw;
    } catch (Exception failure) when (failure is ArgumentException or InvalidOperationException or KeyNotFoundException
        or IOException or UnauthorizedAccessException or Win32Exception or NotSupportedException) {
      return output.Failure(failure, elapsed.ElapsedMilliseconds, processes.Executable);
    }
  }

  private async Task<(int? ExitCode, bool TimedOut)> RunShellAsync(string command, string directory,
      double timeoutSeconds, Action<ReadOnlyMemory<byte>> receiveOutput, CancellationToken cancellation) {
    IShellProcess shell;
    try {
      shell = processes.StartBash(command, directory, environment, receiveOutput);
    } catch (AggregateException failure) {
      throw new ToolCleanupException("Bash launch cleanup failed.", failure);
    }
    Exception? executionFailure = null;
    (int? ExitCode, bool TimedOut) result = default;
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

  private async Task<(int? ExitCode, bool TimedOut)> WaitForShellAsync(IShellProcess shell,
      double timeoutSeconds, CancellationToken cancellation) {
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds), clock ?? TimeProvider.System);
    using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellation, timeout.Token);
    int? exitCode;
    try {
      exitCode = await shell.WaitForExitAsync().WaitAsync(wait.Token).ConfigureAwait(false);
    } catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellation.IsCancellationRequested) {
      await shell.CancelAsync().ConfigureAwait(false);
      cancellation.ThrowIfCancellationRequested();
      return (await shell.WaitForExitAsync().ConfigureAwait(false), true);
    }
    cancellation.ThrowIfCancellationRequested();
    shell.KeepBackgroundProcesses();
    return (exitCode, false);
  }

  private static double TimeoutSeconds(JsonElement arguments) {
    if (!arguments.TryGetProperty("timeout", out JsonElement value))
      return DefaultTimeoutSeconds;
    if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out double seconds)
        || !double.IsFinite(seconds) || seconds <= 0 || seconds * 1000 > int.MaxValue)
      throw new ArgumentException("timeout must be a finite positive number of seconds, at most 2147483.647.");
    return seconds;
  }
}
