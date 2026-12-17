using System.Net.Sockets;
using System.Text.Json;

namespace Urd.Server;

internal sealed record HostRoute(int Parent, string Generation, string Build, string? Attempt) {
  internal static HostRoute Current() {
    string? generation = Environment.GetEnvironmentVariable(BuildHostProtocol.Generation);
    string? build = Environment.GetEnvironmentVariable(BuildHostProtocol.BuildId);
    if (!ProfileDiscovery.Supported || !Guid.TryParseExact(generation, "N", out _) || string.IsNullOrEmpty(build) ||
        !int.TryParse(Environment.GetEnvironmentVariable(BuildHostProtocol.Pid), out int parent) ||
        parent <= 1 || parent != ProcessParent.Id())
      throw new InvalidOperationException();
    return new(parent, generation, build, Environment.GetEnvironmentVariable(BuildHostProtocol.AttemptId));
  }

  internal static bool Valid(string[] args) => args is ["stop" or "restart"] ||
      (args is ["switch" or "keep" or "rollback", var id] && !string.IsNullOrWhiteSpace(id));

  internal static async Task<HostRoute?> FindAsync(string root, int? child, CancellationToken cancellation) {
    var reply = await ProfileDiscovery.QueryAsync(root, ["route"], child, cancellation);
    if (reply?.Result is not { } result)
      return null;
    var route = JsonSerializer.Deserialize<HostRoute>(result);
    return route is { Parent: > 1 } && Guid.TryParseExact(route.Generation, "N", out _) ? route : null;
  }

  internal static async Task<int> RunAsync(string root, string[] command, TextWriter output, TextWriter error) {
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
    try {
      HostRoute route = await FindAsync(root, null, timeout.Token) ?? throw new IOException();
      if (command is ["keep" or "rollback"]) {
        if (string.IsNullOrWhiteSpace(route.Attempt))
          throw new IOException();
        command = [command[0], route.Attempt];
      }
      using var stream = await ProfileChannel.ConnectAsync(root, route.Generation, timeout.Token);
      byte[] header = await ProfileDiscovery.ReadAsync(stream, 256, timeout.Token);
      int descriptor = JsonSerializer.Deserialize<int>(header);
      string hostPath = Path.Combine(root, "urd-host.lock");
      string profilePath = Path.Combine(root, "urd.lock");
      using var host = new ProfileLease(hostPath);
      using var profile = new ProfileLease(profilePath);
      if (ProfileChannel.Peer(stream) != route.Parent ||
          !ProfileChannel.Verify(stream, root, descriptor, hostLease: true) || await FindAsync(root, null, timeout.Token) != route)
        throw new IOException();
      await ProfileDiscovery.WriteAsync(stream, JsonSerializer.SerializeToUtf8Bytes(command), timeout.Token);
      timeout.CancelAfter(TimeSpan.FromMinutes(2));
      byte[] receipt = await ProfileDiscovery.ReadAsync(stream, 4096, timeout.Token);
      HostReceipt result = JsonSerializer.Deserialize<HostReceipt>(receipt) ?? throw new IOException();
      if (result.Action != command[0] || string.IsNullOrEmpty(result.Id) ||
          (command is ["keep" or "rollback", var attempt] && result.Id != attempt) ||
          (command is ["switch", var target] && result.Route?.Build != target))
        throw new IOException();
      if (command is ["stop"]) {
        // Both original leases must be free together. This cannot exclude a later independent launch.
        if (result.Route is not null || !host.TakeReleased() ||
            !profile.TakeReleased())
          throw new IOException();
      } else if (result.Route is not { } current || current.Parent != route.Parent ||
          (command[0] == "keep") != (current.Generation == route.Generation) ||
          await FindAsync(root, null, timeout.Token) != current || !ProfileChannel.Verify(stream, root, descriptor, hostLease: true)) {
        throw new IOException();
      }
      await output.WriteLineAsync(JsonSerializer.Serialize(new { result.Action, result.Id, Build = result.Route?.Build }));
      return 0;
    } catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or SocketException or
        JsonException or OperationCanceledException or ArgumentException or NotSupportedException or EntryPointNotFoundException) {
      await error.WriteLineAsync("Could not confirm the standalone host action. Check status and builds before retrying.");
      return 1;
    }
  }
}

internal sealed record HostReceipt(string Action, string Id, HostRoute? Route);
