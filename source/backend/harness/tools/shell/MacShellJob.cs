using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json;
using static Urd.Core.Tools.UnixShellProtocol;

namespace Urd.Core.Tools;

// A transient launchd job owns one Bash invocation. Only a random rendezvous path, never
// the command or its environment, is sent through launchctl. No service is installed.
[SupportedOSPlatform("macos")]
internal static class MacShellJob {
  internal const string Argument = "--mac-shell-supervisor";
  private const byte Clean = 1;

  private static string Label(Guid id) => $"org.urd.shell.{id:N}";

  internal static async Task<UnixShellOwner> StartAsync(ProcessStartInfo supervisor) {
    await Task.Yield();
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
    var id = Guid.NewGuid();
    string label = Label(id);
    string directory = Directory.CreateTempSubdirectory("urd-sh-").FullName;
    string path = Path.Combine(directory, Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
    NetworkStream? lifetime = null, status = null, output = null;
    try {
      var address = new UnixDomainSocketEndPoint(path);
      using var listener = NewSocket();
      listener.Bind(address);
      listener.Listen(3);
      await LaunchControlAsync(["submit", "-l", label, "--", supervisor.FileName, .. supervisor.ArgumentList,
          Argument, path, id.ToString("N")], deadline.Token).ConfigureAwait(false);
      lifetime = new(await listener.AcceptAsync(deadline.Token).ConfigureAwait(false), ownsSocket: true);
      status = new(await listener.AcceptAsync(deadline.Token).ConfigureAwait(false), ownsSocket: true);
      output = new(await listener.AcceptAsync(deadline.Token).ConfigureAwait(false), ownsSocket: true);
      string listing = await LaunchControlAsync(["list", label], deadline.Token).ConfigureAwait(false);
      int pid = Peer(lifetime);
      if (pid <= 1 || Peer(status) != pid || Peer(output) != pid ||
          !listing.Split('\n').Any(line => line.Trim() == $"\"PID\" = {pid};"))
        throw new IOException("macOS could not verify the launchd supervisor. Bash was not started.");
      var owner = MacShellCoalition.Verify(pid);
      return new(lifetime, new StreamReader(status), output, ConfirmCleanupAsync(lifetime, owner, id));
    } catch (Exception failure) {
      if (lifetime is not null)
        await lifetime.DisposeAsync().ConfigureAwait(false);
      if (status is not null)
        await status.DisposeAsync().ConfigureAwait(false);
      if (output is not null)
        await output.DisposeAsync().ConfigureAwait(false);
      // No request can have been sent until StartAsync returns.
      await RemoveAsync(id).ConfigureAwait(false);
      throw new IOException($"Could not start a private macOS Bash job: {failure.Message}", failure);
    } finally {
      try {
        File.Delete(path);
        Directory.Delete(directory);
      } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
        // An abandoned rendezvous contains no request data.
      }
    }
  }

  private static int Peer(NetworkStream connection) {
    Span<byte> pid = stackalloc byte[sizeof(int)];
    return connection.Socket.GetRawSocketOption(0, 2, pid) == pid.Length ? BitConverter.ToInt32(pid) : 0; // LOCAL_PEERPID
  }

  private static async Task<string> LaunchControlAsync(string[] arguments, CancellationToken cancellation) {
    var info = new ProcessStartInfo("/bin/launchctl") { RedirectStandardOutput = true, RedirectStandardError = true };
    foreach (string argument in arguments)
      info.ArgumentList.Add(argument);
    using var command = Process.Start(info) ?? throw new IOException("Cannot start launchctl.");
    Task<string> output = command.StandardOutput.ReadToEndAsync(cancellation);
    Task<string> error = command.StandardError.ReadToEndAsync(cancellation);
    try {
      await command.WaitForExitAsync(cancellation).ConfigureAwait(false);
    } catch (OperationCanceledException) {
      try { command.Kill(); }
      catch (InvalidOperationException) { /* Exited during cancellation. */ }
      await command.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
      throw;
    }
    if (command.ExitCode != 0)
      throw new IOException($"launchctl {arguments[0]} failed: {(await error.ConfigureAwait(false)).Trim()}");
    return await output.ConfigureAwait(false);
  }

  private static async Task ConfirmCleanupAsync(NetworkStream lifetime, MacShellCoalition owner, Guid id) {
    var response = new byte[1];
    try {
      try {
        if (await lifetime.ReadAsync(response).ConfigureAwait(false) == 1 && response[0] == Clean)
          return;
      } catch (IOException) { /* Lost the connection before receiving confirmation. */ }
      // If the supervisor itself died, reclaim the verified coalition's remaining members.
      // A lost acknowledgement is never success, even when there are no survivors.
      for (int attempt = 0; attempt < 20 && owner.HasLiveTasks; attempt++) {
        owner.StopMembers();
        await Task.Delay(50).ConfigureAwait(false);
      }
    } finally {
      await RemoveAsync(id).ConfigureAwait(false);
    }
    throw new IOException("The macOS Bash job ended without confirming process cleanup.");
  }

  private static async Task RemoveAsync(Guid id) {
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
    string label = Label(id);
    try {
      await LaunchControlAsync(["remove", label], timeout.Token).ConfigureAwait(false);
    } catch (IOException) {
      // The supervisor also unregisters itself to cover server death. Only accept a failed
      // removal if a successful listing confirms that the label is already gone.
      string jobs = await LaunchControlAsync(["list"], timeout.Token).ConfigureAwait(false);
      if (string.IsNullOrWhiteSpace(jobs) || jobs.Contains(label, StringComparison.Ordinal))
        throw;
    }
  }

  internal static async Task<int> RunAsync(string path, Guid id) {
    try {
      return Run(path);
    } finally {
      // submit retains the label even after normal exit. Unregister from the supervisor so
      // server death also releases it. launchd may terminate us during removal.
      await RemoveAsync(id).ConfigureAwait(false);
    }
  }

  private static int Run(string path) {
    try {
      var address = new UnixDomainSocketEndPoint(path);
      using var lifetime = Connect(address);
      using var status = Connect(address);
      using var output = Connect(address);
      // A delayed launch must not take a request from a replacement listener after host death.
      if (!int.TryParse(Path.GetFileName(path), NumberStyles.None, CultureInfo.InvariantCulture, out int server) ||
          server <= 1 || Peer(lifetime) != server || Peer(status) != server || Peer(output) != server)
        return 1;
      lifetime.ReadTimeout = 10000;
      using var writer = new StreamWriter(status) { AutoFlush = true };
      Supervise(lifetime, writer, output.Socket);
      lifetime.WriteByte(Clean);
      return 0;
    } catch (Exception) {
      // No host remains to receive a launch error or the cleanup acknowledgement.
      return 1;
    }
  }

  private static Socket NewSocket() => new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);

  private static NetworkStream Connect(UnixDomainSocketEndPoint address) {
    var socket = NewSocket();
    socket.Connect(address); // Synchronous: Bash must inherit a blocking stdout/stderr socket.
    return new NetworkStream(socket, ownsSocket: true);
  }

  private static void Supervise(NetworkStream lifetime, StreamWriter status, Socket output) {
    MacShellCoalition? job = null;
    int shell = 0;
    try {
      UnixShellRequest request = ReadRequest(lifetime);
      job = MacShellCoalition.ForSupervisor();
      if (lifetime.Socket.Poll(0, SelectMode.SelectRead))
        return;
      shell = MacShellNative.StartBash(request, output);
      status.WriteLine(Ready);
      while (true) {
        if (shell != 0 && MacShellNative.ReapShell(shell) is int code) {
          shell = 0;
          status.WriteLine(code.ToString(CultureInfo.InvariantCulture));
        }
        if (shell == 0 && job.SupervisorAlone)
          return;
        if (lifetime.Socket.Poll(shell == 0 ? 250000 : 10000, SelectMode.SelectRead))
          break;
      }
    } catch (Exception failure) {
      try { status.WriteLine(ErrorPrefix + JsonSerializer.Serialize(failure.Message, UnixShellJson.Default.String)); }
      catch (IOException) { /* The host is gone. */ }
    } finally {
      if (job is not null)
        Stop(job, shell, status);
    }
  }

  private static void Stop(MacShellCoalition job, int shell, StreamWriter status) {
    int retryDelay = 10;
    while (true) {
      try {
        if (shell == 0 && job.SupervisorAlone)
          return;
        job.StopMembers();
        if (shell != 0 && MacShellNative.ReapShell(shell) is int code) {
          shell = 0;
          status.WriteLine(code.ToString(CultureInfo.InvariantCulture));
        }
        Thread.Sleep(retryDelay);
        retryDelay = Math.Min(retryDelay * 2, 250);
      } catch (Exception failure) when (failure is IOException or System.ComponentModel.Win32Exception) {
        // The server bounds its wait and reports uncertainty. Keep ownership and retry.
        Thread.Sleep(250);
      }
    }
  }
}
