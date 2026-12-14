using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Urd.Server;

internal sealed record HostRoute(int Parent, string Generation, string Build, string? Attempt) {
  internal UnixDomainSocketEndPoint Endpoint => new($"\0urd.host.{Generation}");

  internal static HostRoute Current() {
    string? generation = Environment.GetEnvironmentVariable(BuildHostProtocol.Generation);
    string? build = Environment.GetEnvironmentVariable(BuildHostProtocol.BuildId);
    if (!ProfileDiscovery.Supported || !Guid.TryParseExact(generation, "N", out _) || string.IsNullOrEmpty(build) ||
        !int.TryParse(Environment.GetEnvironmentVariable(BuildHostProtocol.Pid), out int parent) ||
        parent <= 1 || parent != getppid())
      throw new InvalidOperationException();
    return new(parent, generation, build, Environment.GetEnvironmentVariable(BuildHostProtocol.AttemptId));
  }

  [DllImport("libc")]
  private static extern int getppid();

  internal static bool Valid(string[] args) => args is ["stop" or "restart"] ||
      (args is ["switch" or "keep" or "rollback", var id] && !string.IsNullOrWhiteSpace(id));

  internal static async Task<HostRoute?> FindAsync(string root, int? child, CancellationToken cancellation) {
    var reply = await ProfileDiscovery.QueryAsync(root, ["route"], child, cancellation);
    return reply?.Result is null ? null : JsonSerializer.Deserialize<HostRoute>(reply.Value.Result);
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
      using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
      await client.ConnectAsync(route.Endpoint, timeout.Token);
      using var stream = new NetworkStream(client);
      byte[] header = await ProfileDiscovery.ReadAsync(stream, 256, timeout.Token);
      int descriptor = JsonSerializer.Deserialize<int>(header);
      string hostPath = Path.Combine(root, "urd-host.lock");
      string profilePath = Path.Combine(root, "urd.lock");
      using var host = LinuxProfileLease.OpenRegularFile(hostPath);
      using var profile = LinuxProfileLease.OpenRegularFile(profilePath);
      if (route.Parent <= 1 || LinuxProfileLease.Peer(client) != route.Parent ||
          !LinuxProfileLease.Verify(client, root, descriptor, hostLease: true) || await FindAsync(root, null, timeout.Token) != route)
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
        if (result.Route is not null || !LinuxProfileLease.TakeReleasedLease(host, hostPath) ||
            !LinuxProfileLease.TakeReleasedLease(profile, profilePath))
          throw new IOException();
      } else if (result.Route is not { } current || current.Parent != route.Parent ||
          (command[0] == "keep") != (current.Generation == route.Generation) ||
          await FindAsync(root, null, timeout.Token) != current || !LinuxProfileLease.Verify(client, root, descriptor, hostLease: true)) {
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
