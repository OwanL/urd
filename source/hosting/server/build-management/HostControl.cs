using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;

namespace Urd.Server;

// Only the host wait loop dispatches commands. A disconnect never cancels an admitted shutdown.
internal sealed class HostControl(string root, FileStream lease, BuildHostStateStore store) : IDisposable {
  private Socket? listener;
  private Socket? caller;
  private string? action;
  private string? id;
  private string? pendingExit;
  private HostRoute? route;

  internal bool Stopping => action == "stop";
  internal bool Restarting => action == "restart";
  internal bool Draining => action is not null;

  internal void Prepare(Process child, string build, string? attempt) {
    listener?.Dispose();
    pendingExit = null;
    route = new HostRoute(Environment.ProcessId, Guid.NewGuid().ToString("N"), build, attempt);
    child.StartInfo.Environment[BuildHostProtocol.Generation] = route.Generation;
    listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
    listener.Bind(route.Endpoint);
    listener.Listen(4);
  }

  internal async Task WaitAsync(Process child, Task exited, Task deadline, CancellationToken stopping) {
    using var waiting = CancellationTokenSource.CreateLinkedTokenSource(stopping);
    while (!child.HasExited && !deadline.IsCompleted && !stopping.IsCancellationRequested) {
      // After a lost admission reply only the child's exit can settle this request.
      // Keep checking trial deadlines, but never let another command replace the intent.
      if (pendingExit is not null) {
        await Task.WhenAny(exited, deadline);
        return;
      }
      Task<Socket> accept = listener!.AcceptAsync(waiting.Token).AsTask();
      if (await Task.WhenAny(accept, exited, deadline) != accept)
        await waiting.CancelAsync();
      Socket? connection = null;
      try {
        connection = await accept;
        if (waiting.IsCancellationRequested || !LinuxProfileLease.SameUser(connection))
          continue;
        using var stream = new NetworkStream(connection);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        timeout.CancelAfter(TimeSpan.FromSeconds(1));
#pragma warning disable S3869 // Descriptor hint; host lease stays open until the wait loop ends.
        int fd = (int)lease.SafeFileHandle.DangerousGetHandle();
#pragma warning restore S3869
        await ProfileDiscovery.WriteAsync(stream, JsonSerializer.SerializeToUtf8Bytes(fd), timeout.Token);
        byte[] request = await ProfileDiscovery.ReadAsync(stream, 4096, timeout.Token);
        if (JsonSerializer.Deserialize<string[]>(request) is not { } args || !HostRoute.Valid(args) ||
            child.HasExited || stopping.IsCancellationRequested)
          continue;
        var decision = await ProfileDiscovery.QueryAsync(root,
            ["host", route!.Generation, fd.ToString(System.Globalization.CultureInfo.InvariantCulture), .. args], child.Id, stopping,
            sent: () => pendingExit = args[0] is "keep" ? null : args[0]);
        if (decision?.Result is not { } reply)
          continue;
        if (JsonSerializer.Deserialize<string>(reply) is not { } accepted) {
          pendingExit = null; // Explicit rejection, not a lost reply.
          continue;
        }
        caller = connection;
        connection = null;
        action = args[0];
        id = accepted;
        if (action != "keep")
          return;
        await ReadyAsync(child, stopping);
      } catch (Exception error) when (error is IOException or SocketException or JsonException or OperationCanceledException) {
        // Bad requests and lost clients do not terminate the host.
      } finally {
        connection?.Dispose();
      }
    }
  }

  internal bool ObserveExit(int code) {
    if (pendingExit is null) {
      Reset();
      return true;
    }
    action = pendingExit;
    return action switch {
      "stop" => code == BuildHostProtocol.StopRequestedExitCode,
      "restart" => code == BuildHostProtocol.RestartRequestedExitCode,
      "switch" => code == BuildHostProtocol.SwitchRequestedExitCode,
      "rollback" => code == BuildHostProtocol.RollbackRequestedExitCode,
      _ => false
    };
  }

  internal async Task ReadyAsync(Process child, CancellationToken stopping) {
    if (caller is null) {
      Reset();
      return;
    }
    BuildHostState state = store.Read();
    bool matches = action switch {
      "keep" => state.LastOutcome is { Status: "promoted" } kept && kept.AttemptId == id && state.CurrentBuildId == route!.Build,
      "rollback" => state.LastOutcome is { Status: "rolled-back" } back && back.AttemptId == id && back.PreviousBuildId == route!.Build,
      "switch" => state.ActiveTrial is { Phase: BuildHostProtocol.AwaitingConfirmation } trial && trial.AttemptId == id &&
          trial.DeadlineUtc > DateTimeOffset.UtcNow && route!.Attempt == id && trial.CandidateBuildId == route.Build,
      "restart" => state.ActiveTrial is null && state.CurrentBuildId == id && route!.Build == id,
      _ => false
    };
    try {
      if (matches && !child.HasExited && await HostRoute.FindAsync(root, child.Id, stopping) == route && !child.HasExited)
        await CompleteAsync(route);
    } catch (OperationCanceledException) when (stopping.IsCancellationRequested) {
      // Signal shutdown owns the remaining work.
    } finally {
      Reset();
    }
  }

  internal bool Restored(BuildTrialState trial) {
    BuildHostState state = store.Read();
    return state.ActiveTrial is null && state.CurrentBuildId == trial.PreviousBuildId &&
        state.LastOutcome is { Status: "rolled-back" } outcome && outcome.AttemptId == trial.AttemptId;
  }

  internal Task StoppedAsync() => caller is null ? Task.CompletedTask : CompleteAsync(null);

  private async Task CompleteAsync(HostRoute? current) {
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
    try {
      using var stream = new NetworkStream(caller!);
      var receipt = new HostReceipt(action!, id!, current);
      await ProfileDiscovery.WriteAsync(stream, JsonSerializer.SerializeToUtf8Bytes(receipt), timeout.Token);
    } catch (Exception error) when (error is IOException or SocketException or OperationCanceledException) {
      // Completion is independent of the caller's lifetime.
    }
  }

  internal void Reset() {
    caller?.Dispose();
    caller = null;
    action = null;
    id = null;
  }

  public void Dispose() {
    listener?.Dispose();
    Reset();
  }
}
