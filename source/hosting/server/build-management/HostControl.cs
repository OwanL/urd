using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;

namespace Urd.Server;

// Only the host wait loop dispatches commands. A disconnect never cancels an admitted shutdown.
internal sealed class HostControl(string root, FileStream lease, BuildHostStateStore store) : IDisposable {
  private ProfileChannel? listener;
  private Stream? caller;
  private string? action;
  private string? id;
  private readonly HashSet<string> requestedExits = new(StringComparer.Ordinal);
  private HostRoute? route;

  internal bool Stopping => action == "stop";
  internal bool Restarting => action == "restart";
  internal bool Draining => action is not null;

  internal void Prepare(Process child, string build, string? attempt) {
    listener?.Dispose();
    requestedExits.Clear();
    route = new HostRoute(Environment.ProcessId, Guid.NewGuid().ToString("N"), build, attempt);
    child.StartInfo.Environment[BuildHostProtocol.Generation] = route.Generation;
    listener = new ProfileChannel(root, route.Generation);
  }

  internal async Task WaitAsync(Process child, Task exited, Task deadline, CancellationToken stopping) {
    using var waiting = CancellationTokenSource.CreateLinkedTokenSource(stopping);
    while (!child.HasExited && !deadline.IsCompleted && !stopping.IsCancellationRequested) {
      Task<Stream> accept = listener!.AcceptAsync(waiting.Token);
      if (await Task.WhenAny(accept, exited, deadline) != accept)
        await waiting.CancelAsync();
      Stream? connection = null;
      try {
        connection = await accept;
        if (waiting.IsCancellationRequested || ProfileChannel.Peer(connection) <= 0)
          continue;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        timeout.CancelAfter(TimeSpan.FromSeconds(1));
#pragma warning disable S3869 // Descriptor hint; host lease stays open until the wait loop ends.
        int fd = (int)lease.SafeFileHandle.DangerousGetHandle();
#pragma warning restore S3869
        await ProfileDiscovery.WriteAsync(connection, JsonSerializer.SerializeToUtf8Bytes(fd), timeout.Token);
        byte[] request = await ProfileDiscovery.ReadAsync(connection, 4096, timeout.Token);
        if (JsonSerializer.Deserialize<string[]>(request) is not { } args || !HostRoute.Valid(args) ||
            child.HasExited || stopping.IsCancellationRequested)
          continue;
        // The child serializes admission. A lost reply must neither freeze the command loop nor
        // erase an earlier possible shutdown when a retry is rejected. Exit codes settle uncertainty.
        bool recorded = false;
        var decision = await ProfileDiscovery.QueryAsync(root,
            ["host", route!.Generation, fd.ToString(System.Globalization.CultureInfo.InvariantCulture), .. args], child.Id, stopping,
            sent: () => recorded = args[0] != "keep" && requestedExits.Add(args[0]));
        if (decision?.Result is not { } reply)
          continue;
        string? accepted = JsonSerializer.Deserialize<string>(reply);
        if (accepted is null) {
          if (recorded)
            requestedExits.Remove(args[0]);
          continue;
        }
        caller = connection;
        connection = null;
        action = args[0];
        id = accepted;
        if (action != "keep")
          return;
        await ReadyAsync(child, stopping);
      } catch (Exception error) when (error is IOException or SocketException or JsonException or OperationCanceledException or UnauthorizedAccessException) {
        // Bad requests and lost clients do not terminate the host.
      } finally {
        if (connection is not null)
          await connection.DisposeAsync();
      }
    }
  }

  internal bool ObserveExit(int code, bool timedOut) {
    if (requestedExits.Count == 0) {
      Reset(); // No request to this child; it may have failed before readiness.
      return true;
    }
    string? drained = code switch {
      BuildHostProtocol.StopRequestedExitCode => "stop",
      BuildHostProtocol.RestartRequestedExitCode => "restart",
      BuildHostProtocol.SwitchRequestedExitCode => "switch",
      BuildHostProtocol.RollbackRequestedExitCode => "rollback",
      _ => null
    };
    if (action is not null)
      return action == drained;
    if (drained is not null && requestedExits.Contains(drained)) {
      action = drained;
      return true;
    }
    // A deliberate deadline kill still requires rollback, even after a lost reply.
    return timedOut;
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
      var receipt = new HostReceipt(action!, id!, current);
      await ProfileDiscovery.WriteAsync(caller!, JsonSerializer.SerializeToUtf8Bytes(receipt), timeout.Token);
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
