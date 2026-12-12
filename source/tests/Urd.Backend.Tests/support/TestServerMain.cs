using System.Text.Json;
using Urd.Core.Tools;
using Urd.Server;

namespace Urd.Backend.Tests.Support;

// This entrypoint exists only in the test assembly. It never constructs a native profile vault.
internal static class TestServerMain {
  public static async Task<int> Main(string[] args) {
    if (OperatingSystem.IsLinux() && LinuxShellSupervisor.TryRun(args, out int supervisorExitCode))
      return supervisorExitCode;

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

  private static Task<int> RunAsync(ServerOptions options, CancellationToken stopping) =>
      Program.RunServerAsync(options, (origin, _) => {
        Console.Out.WriteLine(JsonSerializer.Serialize(new {
          @event = "urd-ready",
          origin = origin.GetLeftPart(UriPartial.Authority)
        }));
      }, null, stopping, warmInstructions: true, testProfileProtector: TestProfileSecrets.Protector);

  // Each blank line requests a fresh profile. Any server exit ends the whole group.
  private static async Task<int> RunGroupAsync(string root) {
    var servers = new List<Task>();
    while (true) {
      var request = Task.Run(Console.ReadLine);
      Task completed = await Task.WhenAny(servers.Append(request));
      if (completed != request) {
        await completed;
        return 1;
      }
      if (await request != "")
        return 0;
      var options = new ServerOptions(Path.Combine(root, $"profile-{servers.Count}"), 0);
      servers.Add(RunAsync(options, CancellationToken.None));
    }
  }
}
