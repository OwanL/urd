using System.Diagnostics;
using System.Text.Json;

namespace Urd.Server;

internal static class ProfileLifecycle {
  internal static async Task<int> RunAsync(string root, string[] args, TextWriter output, TextWriter error, string? caller) {
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
    try {
      if (args is ["start"]) {
        Uri origin = await ProfileDiscovery.FindAsync(root, timeout.Token) ?? await StartAsync(root, timeout.Token);
        await output.WriteLineAsync(origin.GetLeftPart(UriPartial.Authority));
        return 0;
      }
      if (args is ["stop" or "restart"] && caller is not null && ProfileChannel.SameDirectory(root, caller)) {
        await error.WriteLineAsync("To stop or restart this agent's own profile, use an external terminal.");
        return 1;
      }
      if (args is not ["stop" or "restart"] || await HostRoute.FindAsync(root, null, timeout.Token) is not null)
        return await HostRoute.RunAsync(root, args, output, error);
      var launch = ProfileLaunch.Read(root);
      if (args is ["restart"]) {
        if (launch.Launcher is null || !StandaloneLaunch.Allowed())
          throw new IOException();
        Uri origin = await StartAsync(root, timeout.Token, launch);
        await output.WriteLineAsync(origin.GetLeftPart(UriPartial.Authority));
      } else {
        await StopAsync(root, launch, timeout.Token);
        await output.WriteLineAsync("Stopped.");
      }
      return 0;
    } catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or JsonException or
        OperationCanceledException or ArgumentException or NotSupportedException or System.ComponentModel.Win32Exception) {
      await error.WriteLineAsync("Could not verify the launch or action. Check status. Use Start or a standalone host for portable profiles, or the service manager for a service.");
      return 1;
    }
  }

  private static async Task StopAsync(string root, ProfileLaunch launch, CancellationToken cancellation) {
    using var profile = new ProfileLease(Path.Combine(root, "urd.lock"));
    var reply = await ProfileDiscovery.QueryAsync(root, ["portable-stop"], launch.ServerPid, cancellation);
    if (reply?.Result is not { } result || JsonSerializer.Deserialize<string>(result) is not { } stop)
      throw new IOException();
    while (!profile.TakeReleased())
      await Task.Delay(50, cancellation);
    if (!launch.DrainedSuccessfully(root, stop))
      throw new IOException();
  }

  private static ProcessStartInfo? Prepare(string root, string id, bool enrolled) {
    using var profile = new ProfileLease(Path.Combine(root, "urd.lock"));
    string hostPath = Path.Combine(root, "urd-host.lock");
    using var host = File.Exists(hostPath) ? new ProfileLease(hostPath) : null;
    if (host is not null && !host.TakeReleased() || !profile.TakeReleased())
      return null;
    if (!enrolled || !StandaloneLaunch.Allowed())
      throw new IOException();
    return ProfileLaunch.Read(root).StartInfo(root, id);
  }

  private static async Task<Uri> StartAsync(string root, CancellationToken cancellation, ProfileLaunch? restart = null) {
    using var guard = await ProfileLaunch.LockStartAsync(root, cancellation);
    if (restart is null && await ProfileDiscovery.FindAsync(root, cancellation) is { } current)
      return current;
    string id = Guid.NewGuid().ToString("N");
    // Verify the replacement before draining a working server.
    var start = restart?.StartInfo(root, id) ?? Prepare(root, id, guard is not null);
    if (start is null) {
      // A lease owner may still be publishing. Never race it with another launch.
      while (true) {
        await Task.Delay(100, cancellation);
        if (await ProfileDiscovery.FindAsync(root, cancellation) is { } running)
          return running;
      }
    }
    if (restart is not null)
      await StopAsync(root, restart, cancellation);
    using var child = Process.Start(start) ?? throw new IOException();
    while (true) {
      if (child.HasExited && child.ExitCode != 0)
        throw new IOException();
      if (ProfileLaunch.Published(root, id)) {
        var launch = ProfileLaunch.Read(root);
        if (launch.Id == id && await ProfileDiscovery.QueryAsync(root, ["status"], launch.ServerPid, cancellation) is { } ready)
          return ready.Origin;
      }
      await Task.Delay(100, cancellation);
    }
  }
}
