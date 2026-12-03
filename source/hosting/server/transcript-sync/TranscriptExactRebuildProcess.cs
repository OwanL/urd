using System.ComponentModel;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text.Json;
using Urd.Core.Storage;
using Urd.Core.TranscriptProjection;

namespace Urd.Server;

// Both limits are absolute, including CLR startup and native SQLite. The
// working-set margin allows for page granularity; the separate commit limit
// prevents growing private memory by continually paging it out.
internal sealed class TranscriptExactRebuildProcess(string databasePath, string? dotnetHost = null) : ITranscriptExactRebuild {
  internal const long WorkingSetBytes = 63 * 1024 * 1024;
  internal const long CommitBytes = 96 * 1024 * 1024;
  private static readonly TimeSpan ExecutionDeadline = TimeSpan.FromMinutes(2);

  public Task<TranscriptExactRebuildResult> RunAsync(MessageContentExtent extent, TranscriptMarkdownIdentity identity,
      Action<TranscriptMarkdownBlock, byte[]> acceptUnpublished, CancellationToken cancellation) {
    cancellation.ThrowIfCancellationRequested();
    // Neither Linux address-space limits nor macOS advisory RSS limits enforce
    // this ceiling. Do not start the worker without a verified host limit.
    return OperatingSystem.IsWindows() ? RunWindowsAsync(extent, identity, acceptUnpublished, cancellation)
        : Task.FromResult(TranscriptExactRebuildResult.Unavailable);
  }

  [SupportedOSPlatform("windows")]
  private async Task<TranscriptExactRebuildResult> RunWindowsAsync(MessageContentExtent extent, TranscriptMarkdownIdentity identity,
      Action<TranscriptMarkdownBlock, byte[]> acceptUnpublished, CancellationToken cancellation) {
    if (FindCommand() is not { } command)
      return TranscriptExactRebuildResult.Unavailable;
    var pipeId = Guid.NewGuid().ToString("N");
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
    deadline.CancelAfter(ExecutionDeadline);
    try {
      using var pipe = new NamedPipeServerStream(PipeName(pipeId), PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
          PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TranscriptMarkdownFormatter.MaxEncodedBytes,
          TranscriptMarkdownFormatter.MaxEncodedBytes);
      using var child = WindowsExactRebuildProcess.Start(command.Executable, command.Arguments + " " +
          TranscriptExactRebuildChild.Argument + " " + pipeId, WorkingSetBytes, CommitBytes);
      // Closing the last job handle also kills the worker if the host crashes.
      // After a local timeout or cancellation, join it before the lane is free.
      try {
        return await ExchangeAsync(child, pipe, extent, identity, acceptUnpublished, deadline.Token);
      } finally {
        child.Terminate();
        await child.Process.WaitForExitAsync(CancellationToken.None);
      }
    } catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) {
      return TranscriptExactRebuildResult.Failed;
    } catch (Win32Exception) {
      cancellation.ThrowIfCancellationRequested();
      return TranscriptExactRebuildResult.Unavailable;
    } catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException
        or UnauthorizedAccessException or JsonException) {
      cancellation.ThrowIfCancellationRequested();
      return TranscriptExactRebuildResult.Failed;
    }
  }

  [SupportedOSPlatform("windows")]
  private async Task<TranscriptExactRebuildResult> ExchangeAsync(WindowsExactRebuildProcess child, NamedPipeServerStream pipe,
      MessageContentExtent extent, TranscriptMarkdownIdentity identity, Action<TranscriptMarkdownBlock, byte[]> acceptUnpublished,
      CancellationToken cancellation) {
    using var connecting = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
    Task connection = pipe.WaitForConnectionAsync(connecting.Token);
    Task exit = child.Process.WaitForExitAsync(cancellation);
    if (await Task.WhenAny(connection, exit) == exit && !connection.IsCompletedSuccessfully) {
      await connecting.CancelAsync();
      try {
        await connection;
      } catch (OperationCanceledException) when (connecting.IsCancellationRequested) {
        // The worker can fail before opening the pipe.
      }
      await exit;
      return ExitResult(child.Process.ExitCode, complete: false);
    }
    await connection;
    if (!child.OwnsPipeClient(pipe.SafePipeHandle))
      return TranscriptExactRebuildResult.Failed;
    bool complete = false;
    try {
      var request = new TranscriptExactRebuildRequest(TranscriptExactRebuildWire.Version,
          TranscriptMarkdownFormatter.RepresentationVersion, databasePath, extent, identity);
      await TranscriptExactRebuildWire.WriteRequestAsync(pipe, request, cancellation);
      await TranscriptExactRebuildWire.ReadResultAsync(pipe, identity, acceptUnpublished, cancellation);
      complete = true;
    } catch (EndOfStreamException) {
      // An allocation failure or a stale source can end a partial stream. The
      // exit code below distinguishes these from an ordinary crash.
    }
    await exit;
    cancellation.ThrowIfCancellationRequested();
    return ExitResult(child.Process.ExitCode, complete);
  }

  private (string Executable, string Arguments)? FindCommand() {
    string? executable = dotnetHost ?? Environment.ProcessPath;
    if (executable is null || !Path.IsPathFullyQualified(executable)) return null;
    var server = typeof(Program).Assembly;
    if (string.Equals(Path.GetFileName(executable), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
      return (executable, $"\"{server.Location}\"");
    return server == Assembly.GetEntryAssembly() ? (executable, "") : null;
  }

  internal static string PipeName(string id) => "urd-transcript-rebuild-" + id;

  private static TranscriptExactRebuildResult ExitResult(int exitCode, bool complete) => exitCode switch {
    0 when complete => TranscriptExactRebuildResult.Succeeded,
    TranscriptExactRebuildChild.StaleExit => TranscriptExactRebuildResult.Stale,
    TranscriptExactRebuildChild.BudgetExit or unchecked((int)0xc0000017) or unchecked((int)0xc000012d) =>
        TranscriptExactRebuildResult.BudgetExceeded,
    TranscriptExactRebuildChild.UnavailableExit => TranscriptExactRebuildResult.Unavailable,
    _ => TranscriptExactRebuildResult.Failed
  };
}
