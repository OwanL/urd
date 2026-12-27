using System.Diagnostics;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text;

namespace Urd.Core.Tools;

// A chat retains each independent supervisor until its entire call has been reaped.
[SupportedOSPlatform("linux")]
[SupportedOSPlatform("macos")]
internal sealed class UnixChatProcesses(string executable, Func<ProcessStartInfo>? startSupervisor = null,
    TimeProvider? shutdownClock = null, Guid sessionId = default) : IChatProcesses {
  private readonly object stateLock = new();
  private readonly List<UnixShellProcess> calls = [];
  private Task? shutdown;

  public string Executable { get; } = executable;

  public IShellProcess StartBash(string command, string directory, IReadOnlyDictionary<string, string> environment,
      Action<ReadOnlyMemory<byte>> receiveOutput) {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentNullException.ThrowIfNull(environment);
    ArgumentNullException.ThrowIfNull(receiveOutput);
    if (command.Contains('\0'))
      throw new ArgumentException("Shell commands cannot contain NUL.", nameof(command));
    foreach ((string name, string value) in environment) {
      if (string.IsNullOrEmpty(name) || name.Contains('=') || name.Contains('\0') || value is null || value.Contains('\0'))
        throw new ArgumentException("Shell environment requires nonempty names without '=' or NUL, and values without NUL.", nameof(environment));
    }
    var variables = new Dictionary<string, string>(environment, StringComparer.Ordinal);
    if (sessionId != Guid.Empty)
      variables["URD_SESSION_ID"] = sessionId.ToString("D");
    string workingDirectory = Path.GetFullPath(directory);
    var request = new UnixShellRequest(Executable, command, variables, workingDirectory);
    byte[] payload = UnixShellProtocol.SerializeRequest(request);
    lock (stateLock) {
      ObjectDisposedException.ThrowIf(shutdown is not null, this);
      calls.RemoveAll(call => call.IsReclaimed);
      ProcessStartInfo info = startSupervisor?.Invoke() ?? SupervisorStartInfo(AppContext.BaseDirectory);
      Task<UnixShellOwner> owner = OperatingSystem.IsMacOS()
          ? MacShellJob.StartAsync(info) : Task.FromResult(StartLinux(info, workingDirectory));
      var call = new UnixShellProcess(owner, payload, receiveOutput, shutdownClock ?? TimeProvider.System);
      calls.Add(call);
      return call;
    }
  }

  private static UnixShellOwner StartLinux(ProcessStartInfo info, string workingDirectory) {
    // A supervisor runs one small control loop. Don't allocate server GC heaps per host CPU.
    // Bash receives the caller's environment separately, not this runtime setting.
    info.Environment["DOTNET_PROCESSOR_COUNT"] = "1";
    info.ArgumentList.Add(UnixShellProtocol.LinuxArgument);
    info.WorkingDirectory = workingDirectory;
    info.UseShellExecute = false;
    info.RedirectStandardInput = true;
    info.RedirectStandardOutput = true;
    info.RedirectStandardError = true;
    info.StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    info.StandardOutputEncoding = Encoding.UTF8;
    Process supervisor = Process.Start(info) ?? throw new IOException("Could not start the Unix shell supervisor.");
    return new(supervisor.StandardInput.BaseStream, supervisor.StandardOutput, supervisor.StandardError.BaseStream,
        ConfirmExitAsync(supervisor), supervisor);
  }

  private static async Task ConfirmExitAsync(Process process) {
    await process.WaitForExitAsync().ConfigureAwait(false);
    if (process.ExitCode != 0)
      throw new IOException($"Linux shell supervisor exited {process.ExitCode} without confirming process cleanup.");
  }

  public Task KillAllAsync() {
    lock (stateLock) {
      if (shutdown is null || shutdown.IsFaulted)
        shutdown = KillCoreAsync();
      return shutdown;
    }
  }

  public ValueTask DisposeAsync() => new(KillAllAsync());

  private async Task KillCoreAsync() {
    await Task.Yield(); // Fence admission before cleanup can run or complete.
    Task cleanup = Task.WhenAll(calls.Select(call => call.CloseWithChatAsync()));
    try {
      await cleanup.ConfigureAwait(false);
    } catch (Exception failure) {
      throw new AggregateException("Chat process cleanup failed.", cleanup.Exception ?? failure);
    }
    calls.Clear();
  }

  internal static ProcessStartInfo SupervisorStartInfo(string appDirectory) {
    // Never look up the supervisor in the chat directory or PATH. Select once, before sending the request.
    string native = Path.Combine(appDirectory, "Urd.ShellSupervisor");
    if (OperatingSystem.IsLinux() && File.Exists(native))
      return new ProcessStartInfo(native);

    string host = Environment.ProcessPath ?? throw new InvalidOperationException("Could not locate the Urd server executable.");
    var info = new ProcessStartInfo(host);
    if (Path.GetFileName(host) == "dotnet") {
      string? assembly = Assembly.GetEntryAssembly()?.Location;
      if (string.IsNullOrEmpty(assembly))
        throw new InvalidOperationException("Could not locate the Urd server assembly.");
      info.ArgumentList.Add(assembly);
    }
    return info;
  }
}
