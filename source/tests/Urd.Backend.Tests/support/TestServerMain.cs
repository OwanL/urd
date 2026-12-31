using System.Text.Json;
using Urd.Core.Tools;
using Urd.Server;

namespace Urd.Backend.Tests.Support;

// This entrypoint exists only in the test assembly. It never constructs a native profile vault.
internal static class TestServerMain {
  public static async Task<int> Main(string[] args) {
    if (OperatingSystem.IsLinux() && LinuxShellSupervisor.TryRun(args, out int supervisorExitCode))
      return supervisorExitCode;
    if (OperatingSystem.IsMacOS() && args is [MacShellJob.Argument, var pipe, var id] && Guid.TryParseExact(id, "N", out var job))
      return await MacShellJob.RunAsync(pipe, job);

    if ((OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) &&
        args is ["--no-tray", "--test-shell-parent", var directory, var running]) {
      await Tools.UnixChatProcessesTests.RunParentAsync(directory, bool.Parse(running));
      return 0;
    }

    if (args is ["--test-server-group", var root])
      return await RunGroupAsync(root);

    bool runningServer = args.Contains("--test-running-server", StringComparer.Ordinal);
    ServerOptions options;
    try {
      options = ServerOptions.Parse(args.Where(arg => arg != "--test-running-server").ToArray());
    } catch (ArgumentException failure) {
      await Console.Error.WriteLineAsync(failure.Message);
      return 2;
    }

    if (runningServer) {
      await using var server = new RunningServer(options);
      Uri origin = await server.WaitForReadyAsync();
      await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new {
        @event = "urd-ready",
        origin = origin.GetLeftPart(UriPartial.Authority)
      }));
      await Task.Delay(Timeout.InfiniteTimeSpan);
      return 0;
    }

    using var stopping = new CancellationTokenSource();
    Task hostMonitor = BuildParentMonitor.StopWhenHostExitsAsync(stopping);
    try {
      if (stopping.IsCancellationRequested)
        return 0;
      return await RunAsync(options, stopping.Token);
    } catch (Exception failure) {
      await Console.Error.WriteLineAsync(failure.ToString());
      return 1;
    } finally {
      await stopping.CancelAsync();
      await hostMonitor;
    }
  }

  private static Task<int> RunAsync(ServerOptions options, CancellationToken stopping, int id = 0) =>
      Program.RunServerAsync(options, (origin, _) => {
        Console.Out.WriteLine(JsonSerializer.Serialize(new {
          @event = "urd-ready", id,
          origin = origin.GetLeftPart(UriPartial.Authority)
        }));
      }, null, stopping, warmInstructions: true, testProfileProtector: TestProfileSecrets.Protector);

  // The parent serializes commands, not requests to the independent HTTP servers.
  private static async Task<int> RunGroupAsync(string root) {
    var servers = new Dictionary<int, (CancellationTokenSource Stop, Task<int> Run)>();
    int lastId = 0;
    while (true) {
      var request = Task.Run(Console.ReadLine);
      Task completed = await Task.WhenAny(servers.Values.Select(server => (Task)server.Run).Append(request));
      if (completed != request) {
        await completed;
        throw new InvalidOperationException("A test server stopped without a stop request.");
      }
      string? command = await request;
      if (command is null)
        return 0;
      if (command == "start") {
        int id = ++lastId;
        var options = new ServerOptions(Path.Combine(root, $"profile-{id}"), 0);
        Directory.CreateDirectory(options.DataRoot);
        TestStore.Prepare(Path.Combine(options.DataRoot, "urd.sqlite"));
        var stop = new CancellationTokenSource();
        servers.Add(id, (stop, RunAsync(options, stop.Token, id)));
        continue;
      }
      if (command.Split(' ') is not ["stop", var value] || !int.TryParse(value, out int target) ||
          !servers.Remove(target, out var closing))
        throw new InvalidOperationException("Invalid test server command.");
      using (closing.Stop) {
        await closing.Stop.CancelAsync();
        if (await closing.Run != 0)
          throw new InvalidOperationException($"Test server {target} failed to stop.");
      }
      await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new { @event = "urd-stopped", id = target }));
    }
  }
}
