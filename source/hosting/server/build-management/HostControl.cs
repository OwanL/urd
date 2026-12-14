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
  private string? dispatched;
  private HostRoute? route;

  internal bool Stopping => action == "stop";
  internal bool Restarting => action == "restart";
  internal bool Draining => action is not null;

  internal void Prepare(Process child, string build, string? attempt) {
    listener?.Dispose();
    dispatched = null;
    route = new HostRoute(Environment.ProcessId, Guid.NewGuid().ToString("N"), build, attempt);
    child.StartInfo.Environment[BuildHostProtocol.Generation] = route.Generation;
    listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
    listener.Bind(route.Endpoint);
    listener.Listen(4);
  }

  internal async Task WaitAsync(Process child, Task exited, Task deadline, CancellationToken stopping) {
    using var waiting = CancellationTokenSource.CreateLinkedTokenSource(stopping);
    while (!child.HasExited && !deadline.IsCompleted && !stopping.IsCancellationRequested) {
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
        dispatched = args[0];
        var decision = await ProfileDiscovery.QueryAsync(root,
            ["host", route!.Generation, fd.ToString(System.Globalization.CultureInfo.InvariantCulture), .. args], child.Id, stopping);
        if (decision?.Result is not { } reply || JsonSerializer.Deserialize<string>(reply) is not { } accepted)
          continue;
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
    int expected = action switch {
      "stop" => BuildHostProtocol.StopRequestedExitCode,
      "restart" => BuildHostProtocol.RestartRequestedExitCode,
      "switch" => BuildHostProtocol.SwitchRequestedExitCode,
      "rollback" => BuildHostProtocol.RollbackRequestedExitCode,
      _ => -1
    };
    if (action is not null && dispatched == action)
      return code == expected;
    Reset();
    // A lost admission reply must not turn an accepted trial stop into a relaunch.
    if (dispatched == "stop" && code == BuildHostProtocol.StopRequestedExitCode)
      action = "stop";
    else if (dispatched == "restart" && code == BuildHostProtocol.RestartRequestedExitCode)
      action = "restart";
    return true;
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
