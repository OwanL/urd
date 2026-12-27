using System.ComponentModel;
using System.Globalization;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Urd.Core.Tools;

[SupportedOSPlatform("linux")]
[SupportedOSPlatform("macos")]
internal sealed class UnixShellProcess : IShellProcess {
  private static readonly TimeSpan ShutdownDeadline = TimeSpan.FromSeconds(10);
  private readonly object stateLock = new();
  private readonly TimeProvider shutdownClock;
  private UnixShellOwner? connected;
  private readonly Task ownerExit;
  private readonly Task<int?> completion;
  private Task<bool>? cancellation;
  private bool keepBackgroundProcesses;
  private int stopRequested;
  private volatile bool abandonOutput;

  public UnixShellProcess(Task<UnixShellOwner> owner, byte[] request, Action<ReadOnlyMemory<byte>> receiveOutput,
      TimeProvider shutdownClock) {
    this.shutdownClock = shutdownClock;
    ownerExit = ConfirmOwnerExitAsync(owner);
    completion = Task.Run(() => ReadUntilShellExitAsync(owner, request, receiveOutput));
    _ = ReleaseOwnerAsync(owner);
  }

  public Task<int?> WaitForExitAsync() => completion;

  public Task<bool> CancelAsync() {
    lock (stateLock)
      return keepBackgroundProcesses ? Task.FromResult(true) : cancellation ??= CancelCoreAsync();
  }

  public void KeepBackgroundProcesses() {
    lock (stateLock) {
      if (!completion.IsCompletedSuccessfully || cancellation is not null)
        throw new InvalidOperationException("Only a completed, uncancelled shell can leave background processes.");
      keepBackgroundProcesses = true;
    }
  }

  public ValueTask DisposeAsync() => new(CancelAsync());

  internal bool IsReclaimed => ownerExit.IsCompletedSuccessfully && completion.IsCompleted;

  internal Task CloseWithChatAsync() {
    lock (stateLock) {
      keepBackgroundProcesses = false;
      if (cancellation is null || cancellation.IsFaulted)
        cancellation = CancelCoreAsync();
      return RequireConfirmedShutdownAsync(cancellation);
    }
  }

  private async Task<bool> CancelCoreAsync() {
    try {
      RequestStop();
      await ownerExit.WaitAsync(ShutdownDeadline, shutdownClock).ConfigureAwait(false);
      return true;
    } catch (TimeoutException) {
      // The supervisor still owns any live child and retries cleanup. Stop forwarding output so
      // the timed-out tool can finish after its current output callback has returned.
      abandonOutput = true;
      return false;
    } catch {
      abandonOutput = true;
      throw;
    } finally {
      // Even an unconfirmed stop must join the last callback before BashCommand disposes its output.
      await ObserveCompletionAsync().ConfigureAwait(false);
    }
  }

  private async Task RequireConfirmedShutdownAsync(Task<bool> cancellation) {
    bool confirmed = await cancellation.ConfigureAwait(false);
    if (!confirmed)
      await ownerExit.WaitAsync(ShutdownDeadline, shutdownClock).ConfigureAwait(false);
  }

  private void RequestStop() {
    // EOF requests a stop even if the parent process exits abruptly. No control fd reaches Bash.
    if (Interlocked.Exchange(ref stopRequested, 1) == 0)
      Volatile.Read(ref connected)?.Stop();
  }

  private async Task<int?> ReadUntilShellExitAsync(Task<UnixShellOwner> startup, byte[] request,
      Action<ReadOnlyMemory<byte>> receiveOutput) {
    var owner = await startup.ConfigureAwait(false);
    Volatile.Write(ref connected, owner);
    using (var status = owner.Status)
    using (var output = owner.Output) {
      try {
        if (Volatile.Read(ref stopRequested) != 0) {
          owner.Stop();
          return null;
        }
        await owner.Lifetime.WriteAsync(request).AsTask().WaitAsync(ShutdownDeadline).ConfigureAwait(false);
        string? launch = await status.ReadLineAsync().WaitAsync(ShutdownDeadline).ConfigureAwait(false);
        if (launch is null && Volatile.Read(ref stopRequested) != 0)
          return null;
        if (launch != UnixShellProtocol.Ready)
          throw ProtocolError(launch, "Unix shell supervisor did not confirm Bash launch.");

        Task<string?> shellExit = status.ReadLineAsync();
        var buffer = new byte[4096];
        while (!shellExit.IsCompleted) {
          if (abandonOutput)
            return null;
          // Give the exit reader a turn between snapshots without throttling a busy pipe.
          if (DrainOutput(output, buffer, receiveOutput))
            await Task.Yield();
          else if (!shellExit.IsCompleted)
            await Task.WhenAny(shellExit, Task.Delay(10)).ConfigureAwait(false);
        }

        string? finalStatus = await shellExit.ConfigureAwait(false);
        // A snapshot after observing shell exit includes its last writes, but a pipe-holding
        // descendant cannot postpone normal completion by keeping the pipe open or readable.
        DrainOutput(output, buffer, receiveOutput);
        if (!int.TryParse(finalStatus, NumberStyles.None, CultureInfo.InvariantCulture, out int code))
          throw ProtocolError(finalStatus, "Unix shell supervisor did not report the Bash exit status.");
        return code;
      } catch (Exception failure) when (Volatile.Read(ref stopRequested) != 0 && failure is IOException or ObjectDisposedException) {
        return null;
      } catch (Exception failure) {
        RequestStop();
        try {
          await ownerExit.WaitAsync(ShutdownDeadline, shutdownClock).ConfigureAwait(false);
        } catch (Exception cleanup) {
          throw new AggregateException("Shell output failed and process cleanup also failed.", failure, cleanup);
        }
        throw;
      }
    }
  }

  private static bool DrainOutput(Stream output, byte[] buffer, Action<ReadOnlyMemory<byte>> receiveOutput) {
    int remaining;
    if (output is NetworkStream socket)
      remaining = socket.Socket.Available;
    else if (ioctl(((PipeStream)output).SafePipeHandle, 0x541B, out remaining) < 0) // Linux FIONREAD
      throw new Win32Exception(Marshal.GetLastPInvokeError(), "Inspect Bash output pipe");
    if (remaining == 0)
      return false;
    while (remaining > 0) {
      int count = output.Read(buffer, 0, Math.Min(buffer.Length, remaining));
      if (count == 0)
        return false;
      receiveOutput(buffer.AsMemory(0, count));
      remaining -= count;
    }
    return true;
  }

  [DllImport("libc", SetLastError = true)]
  private static extern int ioctl(SafePipeHandle descriptor, nuint request, out int result);

  private static IOException ProtocolError(string? status, string fallback) {
    if (status?.StartsWith(UnixShellProtocol.ErrorPrefix, StringComparison.Ordinal) != true)
      return new IOException(fallback);
    string message = status[UnixShellProtocol.ErrorPrefix.Length..];
    return new IOException(JsonSerializer.Deserialize(message, UnixShellJson.Default.String) ?? fallback);
  }

  private static async Task ConfirmOwnerExitAsync(Task<UnixShellOwner> startup) {
    // Before connection there can be no request and hence no launched shell.
    await ((Task)startup).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    if (startup.IsCompletedSuccessfully)
      await startup.Result.Cleanup.ConfigureAwait(false);
  }

  private async Task ObserveCompletionAsync() =>
      await ((Task)completion).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

  private async Task ReleaseOwnerAsync(Task<UnixShellOwner> startup) {
    await Task.WhenAll(ownerExit, ObserveCompletionAsync()).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    RequestStop();
    if (startup.IsCompletedSuccessfully)
      startup.Result.Dispose();
  }
}
