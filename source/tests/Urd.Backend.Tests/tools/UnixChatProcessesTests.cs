using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.Providers;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

[SupportedOSPlatform("linux")]
[SupportedOSPlatform("macos")]
public sealed class UnixChatProcessesTests {
  private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);
  private const string Bash = "/bin/bash";
  // macOS ships Perl, not the util-linux setsid executable. Drop the environment as well as the group.
  private static string StartDescendants => OperatingSystem.IsMacOS()
      ? """
      /usr/bin/perl -MPOSIX -e 'exit 0 if fork; POSIX::setsid() > 0 or die; %ENV = (); exec "/bin/bash", "-c", q{trap "" TERM HUP; echo "$$" > detached.pid; /bin/sleep 60 & echo "$!" > nested.pid; wait}'
      """
      : """
      setsid -f /bin/bash -c 'trap "" TERM HUP; echo "$BASHPID" > detached.pid; sleep 60 & echo "$!" > nested.pid; wait'
      """;

  [Fact]
  public async Task ManagedFallbackIsOnlyForAnAbsentSupervisorNotAnUnconfirmedLaunch() {
    if (!OperatingSystem.IsLinux())
      return;
    using var app = new UnixShellTestFolder();
    using var workdir = new UnixShellTestFolder();
    ProcessStartInfo SelectSupervisor() => UnixChatProcesses.SupervisorStartInfo(app.Path);
    Assert.Equal(Environment.ProcessPath, SelectSupervisor().FileName);

    // The helper sees a request and makes a change but exits before confirming the launch.
    string native = Path.Combine(app.Path, "Urd.ShellSupervisor");
    await File.WriteAllTextAsync(native, "#!/bin/bash\nhead -c 4 >/dev/null\necho attempt >> attempts\n");
    File.SetUnixFileMode(native, UnixFileMode.UserRead | UnixFileMode.UserExecute);
    await using var chat = new UnixChatProcesses(Bash, SelectSupervisor);
    await using IShellProcess call = chat.StartBash("echo attempt >> attempts", workdir.Path, EnvironmentVariables(), _ => { });
    await Assert.ThrowsAsync<IOException>(() => call.WaitForExitAsync().WaitAsync(Deadline));
    Assert.Equal("attempt\n", await File.ReadAllTextAsync(Path.Combine(workdir.Path, "attempts")));
  }

  [Fact]
  [SupportedOSPlatform("macos")]
  public void MacSupervisorRejectsTheServersOwnCoalition() {
    if (OperatingSystem.IsMacOS())
      Assert.Throws<IOException>(() => MacShellCoalition.Verify(Environment.ProcessId));
  }

  [Fact]
  public async Task MacRefusesAConnectionFromTheJobsChildWithoutRunningTheCommand() {
    if (!OperatingSystem.IsMacOS())
      return;
    using var folder = new UnixShellTestFolder();
    // The real supervisor connects, but launchd owns the wrapper, not its child.
    var wrapper = new ProcessStartInfo(Bash);
    wrapper.ArgumentList.Add("-c");
    wrapper.ArgumentList.Add("\"$@\"; exit $?");
    wrapper.ArgumentList.Add("wrapper");
    var supervisor = SupervisorStartInfo();
    wrapper.ArgumentList.Add(supervisor.FileName);
    foreach (string argument in supervisor.ArgumentList)
      wrapper.ArgumentList.Add(argument);
    await using var chat = new UnixChatProcesses(Bash, () => wrapper);
    await using var call = chat.StartBash(": > started", folder.Path, EnvironmentVariables(), _ => { });
    var failure = await Assert.ThrowsAsync<IOException>(() => call.WaitForExitAsync().WaitAsync(Deadline));
    Assert.Contains("could not verify the launchd supervisor", failure.Message, StringComparison.Ordinal);
    Assert.False(File.Exists(Path.Combine(folder.Path, "started")));
  }

  [Fact]
  public async Task EachChatSuppliesItsOwnSessionWithoutChangingTheSharedEnvironment() {
    if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
      return;
    using var folder = new UnixShellTestFolder();
    var environment = EnvironmentVariables();
    environment["URD_SESSION_ID"] = "inherited";
    environment["URD_PROFILE_ROOT"] = folder.Path;
    foreach (Guid id in new[] { Guid.NewGuid(), Guid.NewGuid() }) {
      await using var chat = new UnixChatProcesses(Bash, SupervisorStartInfo, sessionId: id);
      using var output = new MemoryStream();
      await using var call = chat.StartBash("printf '%s' \"$URD_SESSION_ID:$URD_PROFILE_ROOT\"", folder.Path,
          environment, bytes => output.Write(bytes.Span));
      Assert.Equal(0, await call.WaitForExitAsync().WaitAsync(Deadline));
      Assert.Equal($"{id:D}:{folder.Path}", Encoding.UTF8.GetString(output.ToArray()));
    }
    Assert.Equal("inherited", environment["URD_SESSION_ID"]);
  }

  [Fact]
  public async Task NonzeroShellExitStreamsAndPreservesPipeHoldingChildrenUntilChatClose() {
    if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
      return;
    using var folder = new UnixShellTestFolder();
    await using var chat = NewChat();
    using var output = new MemoryStream();
    await using IShellProcess call = chat.StartBash("""
        shopt -q login_shell && exit 90
        read -r unexpected && exit 91
        printf '%s\n' "$PWD" "$URD_TEST" "$urd_test"
        printf '%s\n' 'stderr ☃' >&2
        sleep 60 & echo "$!" > direct.pid
        """ + "\n" + StartDescendants + "\nexit 3", folder.Path,
        new Dictionary<string, string> { ["PATH"] = "/usr/bin:/bin", ["URD_TEST"] = "supplied ☃", ["urd_test"] = "case sensitive" },
        bytes => output.Write(bytes.Span));
    Assert.Equal(3, await call.WaitForExitAsync().WaitAsync(Deadline));
    call.KeepBackgroundProcesses();
    await call.DisposeAsync();
    string text = Encoding.UTF8.GetString(output.ToArray());
    Assert.Contains(folder.Path, text, StringComparison.Ordinal);
    Assert.Contains("supplied ☃\ncase sensitive\n", text, StringComparison.Ordinal);
    Assert.Contains("stderr ☃", text, StringComparison.Ordinal);
    int direct = await folder.ReadPidAsync("direct.pid");
    int detached = await folder.ReadPidAsync("detached.pid");
    int nested = await folder.ReadPidAsync("nested.pid");
    Assert.All(new[] { direct, detached, nested }, pid => Assert.True(IsPresent(pid)));
    await chat.KillAllAsync().WaitAsync(Deadline);
    Assert.All(new[] { direct, detached, nested }, pid => Assert.False(IsPresent(pid)));
    Assert.Throws<ObjectDisposedException>(() => chat.StartBash(":", folder.Path, EnvironmentVariables(), _ => { }));
  }

  [Fact]
  public async Task SustainedOutputPreservesTheTailAndCompleteSpill() {
    if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
      return;
    using var folder = new UnixShellTestFolder();
    await using var chat = NewChat();
    var tool = new BashTool(chat, EnvironmentVariables());
    var context = new ToolContext(folder.Path, Guid.NewGuid(), "output-test", false, _ => { });
    const string command = "printf '%08d ☃\\n' {1..20000}; printf 'last write' >&2";
    ToolOutput result = await tool.RunAsync(JsonSerializer.SerializeToElement(new { command }),
        context, CancellationToken.None).WaitAsync(Deadline);
    string path = Assert.IsType<ToolOutputSpill>(result.Spill).Path;
    try {
      Assert.False(result.IsError, result.Text);
      Assert.Contains("00020000 ☃\nlast write", result.Text, StringComparison.Ordinal);
      string expected = string.Concat(Enumerable.Range(1, 20_000).Select(i => $"{i:D8} ☃\n")) + "last write";
      Assert.Equal(expected, await File.ReadAllTextAsync(path));
    } finally {
      File.Delete(path);
    }
  }

  [Fact]
  public async Task CancellingRunningShellReapsDetachedDescendantsButNotSiblingCallsOrChats() {
    if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
      return;
    using var folder = new UnixShellTestFolder();
    await using var chat = NewChat();
    await using var otherChat = NewChat();
    await using IShellProcess earlier = chat.StartBash("sleep 60 & echo $! > earlier.pid", folder.Path, EnvironmentVariables(), _ => { });
    Assert.Equal(0, await earlier.WaitForExitAsync().WaitAsync(Deadline));
    earlier.KeepBackgroundProcesses();
    int earlierPid = await folder.ReadPidAsync("earlier.pid");
    await using IShellProcess sibling = otherChat.StartBash("sleep 60 & echo $! > sibling.pid", folder.Path, EnvironmentVariables(), _ => { });
    Assert.Equal(0, await sibling.WaitForExitAsync().WaitAsync(Deadline));
    sibling.KeepBackgroundProcesses();
    int siblingPid = await folder.ReadPidAsync("sibling.pid");

    await using IShellProcess active = chat.StartBash(StartDescendants + "\necho $$ > shell.pid\nsleep 60", folder.Path,
        EnvironmentVariables(), _ => { });
    int shell = await folder.ReadPidAsync("shell.pid");
    int detached = await folder.ReadPidAsync("detached.pid");
    int nested = await folder.ReadPidAsync("nested.pid");
    await active.CancelAsync().WaitAsync(Deadline);
    Assert.Equal(137, await active.WaitForExitAsync().WaitAsync(Deadline));
    Assert.All(new[] { shell, detached, nested }, pid => Assert.False(IsPresent(pid)));
    Assert.True(IsPresent(earlierPid));
    Assert.True(IsPresent(siblingPid));
    await chat.KillAllAsync().WaitAsync(Deadline);
    Assert.False(IsPresent(earlierPid));
    Assert.True(IsPresent(siblingPid));
    await otherChat.KillAllAsync().WaitAsync(Deadline);
    Assert.False(IsPresent(siblingPid));
  }

  [Fact]
  public async Task StopJoinsAnInFlightOutputCallback() {
    if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
      return;
    using var folder = new UnixShellTestFolder();
    await using var chat = NewChat();
    using var release = new ManualResetEventSlim();
    var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    await using IShellProcess call = chat.StartBash("echo $$ > shell.pid; echo ready; sleep 60", folder.Path,
        EnvironmentVariables(), _ => {
          reading.TrySetResult();
          if (!release.Wait(Deadline))
            throw new TimeoutException("Output callback was not released.");
        });
    await reading.Task.WaitAsync(Deadline);
    int shell = await folder.ReadPidAsync("shell.pid");
    Task stop = call.CancelAsync();
    try {
      await WaitUntilAsync(() => !IsPresent(shell));
      Assert.False(stop.IsCompleted);
    } finally {
      release.Set();
    }
    await stop.WaitAsync(Deadline);
  }

  [Fact]
  public async Task OutputFaultStillReapsOwnedProcesses() {
    if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
      return;
    using var folder = new UnixShellTestFolder();
    await using var chat = NewChat();
    await using IShellProcess call = chat.StartBash("sleep 60 & echo $! > direct.pid\necho test\nwait", folder.Path,
        EnvironmentVariables(), _ => throw new InvalidOperationException("fixture output fault"));
    int child = await folder.ReadPidAsync("direct.pid");
    var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => call.WaitForExitAsync().WaitAsync(Deadline));
    Assert.Equal("fixture output fault", failure.Message);
    Assert.False(IsPresent(child));
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task AbruptParentDeathReapsDetachedDescendants(bool shellStillRunning) {
    if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
      return;
    using var folder = new UnixShellTestFolder();
    await using var backend = new ServerProcess(["--test-shell-parent", folder.Path, shellStillRunning.ToString()]);
    int detached = await folder.ReadPidAsync("detached.pid");
    int nested = await folder.ReadPidAsync("nested.pid");
    Assert.Equal("ready", await backend.Output.ReadLineAsync().WaitAsync(Deadline));
    Assert.True(IsPresent(detached));
    Assert.True(IsPresent(nested));
    await backend.CrashRootAsync();
    await WaitUntilAsync(() => !IsPresent(detached) && !IsPresent(nested));
  }

  // Run in a disposable test-server process. Its abrupt death drops the sole lifetime writer.
  internal static async Task RunParentAsync(string directory, bool shellStillRunning) {
    await using var chat = NewChat();
    string command = shellStillRunning ? StartDescendants + "\nsleep 60" : StartDescendants;
    await using var call = chat.StartBash(command, directory, EnvironmentVariables(), _ => { });
    if (!shellStillRunning) {
      Assert.Equal(0, await call.WaitForExitAsync().WaitAsync(Deadline));
      call.KeepBackgroundProcesses();
      await call.DisposeAsync();
    }
    await Console.Out.WriteLineAsync("ready");
    await Task.Delay(Timeout.InfiniteTimeSpan);
  }

  [Fact]
  public async Task BashWorkdirOverridesOnlyOneCallAndResolvesFromTheSavedDirectory() {
    if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
      return;
    using var folder = new UnixShellTestFolder();
    const string child = "a dir with $spaces";
    string absolute = Directory.CreateDirectory(Path.Combine(folder.Path, child)).FullName;
    await using var chat = NewChat();
    var tool = new BashTool(chat, EnvironmentVariables());
    const string command = "printf '%s' \"$PWD\"";
    Assert.Equal(absolute, await Run(new { command, workdir = child, background = true, timeoutSeconds = 10 }, true));
    Assert.Equal(folder.Path, await Run(new { command }));
    Assert.Equal(absolute, await Run(new { command, workdir = absolute, timeout = 10 }));
    Assert.Equal(folder.Path, await Run(new { command }));

    async Task<string> Run(object arguments, bool background = false) {
      var call = new LlmToolCall("workdir", "bash", JsonSerializer.SerializeToElement(arguments));
      var result = await ToolInvoker.InvokeAsync(Guid.NewGuid(), call, [tool], [AgentToolDeclaration.Create(tool)],
          folder.Path, false, background, static () => false, CancellationToken.None).WaitAsync(Deadline);
      Assert.NotNull(result);
      Assert.False(result.Output.IsError, result.Output.Text);
      return result.Output.Text;
    }
  }

  [Theory]
  [InlineData(null)]
  [InlineData(1)]
  [InlineData("")]
  [InlineData("  ")]
  [InlineData("bad\0path")]
  [InlineData("missing")]
  [InlineData("file.txt")]
  public async Task InvalidWorkdirRejectsTheCallBeforeStartingBash(object? workdir) {
    if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
      return;
    using var folder = new UnixShellTestFolder();
    await File.WriteAllTextAsync(Path.Combine(folder.Path, "file.txt"), "not a directory");
    bool started = false;
    await using var chat = new UnixChatProcesses(Bash, () => {
      started = true;
      return SupervisorStartInfo();
    });
    var tool = new BashTool(chat, EnvironmentVariables());
    var context = new ToolContext(folder.Path, Guid.NewGuid(), "workdir-test", false, _ => { });
    JsonElement arguments = JsonSerializer.SerializeToElement(new { command = ":", workdir });
    ToolOutput result = await tool.RunAsync(arguments, context, CancellationToken.None).WaitAsync(Deadline);
    Assert.False(started);
    Assert.True(result.IsError, result.Text);
    Assert.Contains("workdir", result.Text, StringComparison.Ordinal);
  }

  [Theory]
  [InlineData("\"timeoutSeconds\": 120000", "120 seconds")]
  [InlineData("\"timeoutSeconds\": 3600.1", "3600")]
  [InlineData("\"timeoutSeconds\": 0", "positive")]
  [InlineData("\"timeoutSeconds\": -1", "positive")]
  [InlineData("\"timeoutSeconds\": 1e999", "finite")]
  [InlineData("\"timeoutSeconds\": 3600001", "Use seconds, not milliseconds")]
  [InlineData("\"timeoutSeconds\": \"120\"", "positive")]
  [InlineData("\"timeout\": 120000", "milliseconds")]
  [InlineData("\"timeout\": 60, \"timeoutSeconds\": 60", "timeoutSeconds")]
  public async Task InvalidTimeoutRejectsTheCallBeforeStartingBash(string options, string hint) {
    if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
      return;
    using var folder = new UnixShellTestFolder();
    await using var chat = NewChat();
    var tool = new BashTool(chat, EnvironmentVariables());
    var context = new ToolContext(folder.Path, Guid.NewGuid(), "timeout-test", false, _ => { });
    JsonElement arguments = JsonElement.Parse($$"""{"command": ": > started", {{options}}}""");
    ToolOutput result = await tool.RunAsync(arguments, context, CancellationToken.None).WaitAsync(Deadline);
    Assert.False(File.Exists(Path.Combine(folder.Path, "started")));
    Assert.True(result.IsError);
    Assert.Contains("timeoutSeconds", result.Text, StringComparison.Ordinal);
    Assert.Contains(hint, result.Text, StringComparison.Ordinal);
  }

  [Theory]
  [InlineData(null, 120)]
  [InlineData("timeoutSeconds", 3600)]
  [InlineData("timeout", 300)]
  [InlineData("timeoutSeconds", 0.5)]
  public async Task BashSchedulesTheExpectedDeadlineAndPreservesPartialOutput(string? option, double seconds) {
    if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
      return;
    using var folder = new UnixShellTestFolder();
    await using var chat = NewChat();
    var clock = new ManualProviderClock();
    var command = new BashCommand(chat, EnvironmentVariables(), clock);
    var context = new ToolContext(folder.Path, Guid.NewGuid(), "timeout-test", false, _ => { });
    var arguments = new Dictionary<string, object> { ["command"] = "printf partial; echo $$ > shell.pid; sleep 60" };
    if (option is not null)
      arguments[option] = seconds;
    Task<ToolOutput> running = command.RunAsync(JsonSerializer.SerializeToElement(arguments), context, CancellationToken.None);
    TimeSpan delay = await clock.NextDelayAsync();
    // Wait for the write, not a guess at how quickly the supervisor can start Bash.
    await folder.ReadPidAsync("shell.pid");
    clock.Advance(delay);
    ToolOutput result = await running.WaitAsync(Deadline);
    Assert.Equal(TimeSpan.FromSeconds(seconds), delay);
    Assert.True(result.IsError);
    Assert.True(result.Details!.Value.GetProperty("timedOut").GetBoolean());
    string expected = string.Create(CultureInfo.InvariantCulture, $"partial\n\nCommand timed out after {seconds} seconds");
    Assert.StartsWith(expected, result.Text, StringComparison.Ordinal);
  }

  [Fact]
  public async Task EmptyOutputBeforeTheDeadlineIsNotATimeout() {
    if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
      return;
    using var folder = new UnixShellTestFolder();
    await using var chat = NewChat();
    var tool = new BashTool(chat, EnvironmentVariables());
    var context = new ToolContext(folder.Path, Guid.NewGuid(), "timeout-test", false, _ => { });
    ToolOutput result = await tool.RunAsync(JsonElement.Parse("""{"command":":","timeoutSeconds":10}"""),
        context, CancellationToken.None).WaitAsync(Deadline);
    Assert.False(result.IsError);
    Assert.False(result.Details!.Value.GetProperty("timedOut").GetBoolean());
    Assert.Equal("(no output)", result.Text);
  }

  [Fact]
  public async Task UnconfirmedStopReturnsToolErrorAndChatShutdownStillWaitsForOwner() {
    if (!OperatingSystem.IsLinux())
      return;
    using var folder = new UnixShellTestFolder();
    string ownerPath = System.IO.Path.Combine(folder.Path, "owner.pid");
    string releasePath = System.IO.Path.Combine(folder.Path, "release-owner");
    ProcessStartInfo FakeSupervisor() {
      var info = new ProcessStartInfo(Bash);
      info.ArgumentList.Add("-c");
      info.ArgumentList.Add("""
          printf '%s\n' "$$" > "$1"
          printf 'ready\n'
          printf 'partial output\n' >&2
          cat >/dev/null
          while [ ! -e "$2" ]; do sleep 0.01; done
          exit 0
          """);
      info.ArgumentList.Add("fake-supervisor");
      info.ArgumentList.Add(ownerPath);
      info.ArgumentList.Add(releasePath);
      return info;
    }
    var clock = new ManualProviderClock();
    await using var chat = new UnixChatProcesses(Bash, FakeSupervisor, clock);
    try {
      var tool = new BashTool(chat, EnvironmentVariables());
      var context = new ToolContext(folder.Path, Guid.NewGuid(), "unconfirmed-stop", false, _ => { });
      Task<ToolOutput> running = tool.RunAsync(JsonSerializer.SerializeToElement(new { command = "sleep 60", timeoutSeconds = 0.2 }),
          context, CancellationToken.None).WaitAsync(Deadline);
      TimeSpan cleanup = await clock.NextDelayAsync();
      Assert.Equal(TimeSpan.FromSeconds(10), cleanup);
      Assert.False(running.IsCompleted);
      clock.Advance(cleanup);
      ToolOutput result = await running;
      Assert.True(result.IsError);
      Assert.Contains("partial output", result.Text, StringComparison.Ordinal);
      Assert.Contains("cleanup could not be confirmed", result.Text, StringComparison.Ordinal);
      Assert.Contains("The command may still be running.", result.Text, StringComparison.Ordinal);
      Assert.True(result.Details!.Value.GetProperty("processMayStillBeRunning").GetBoolean());
      Assert.Equal(JsonValueKind.Null, result.Details.Value.GetProperty("exitCode").ValueKind);
      int owner = await folder.ReadPidAsync("owner.pid");
      Assert.True(IsPresent(owner));

      Task shutdown = chat.KillAllAsync();
      Assert.Equal(cleanup, await clock.NextDelayAsync());
      Assert.False(shutdown.IsCompleted);
      await File.WriteAllTextAsync(releasePath, "release");
      await shutdown.WaitAsync(Deadline);
      Assert.False(IsPresent(owner));
    } finally {
      await File.WriteAllTextAsync(releasePath, "release");
      await chat.KillAllAsync().WaitAsync(Deadline);
    }
  }

  [Fact]
  public async Task MissingBashReportsLaunchFailureButCleanupIsConfirmed() {
    if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
      return;
    using var folder = new UnixShellTestFolder();
    await using var chat = new UnixChatProcesses(System.IO.Path.Combine(folder.Path, "missing-bash"), SupervisorStartInfo);
    await using IShellProcess call = chat.StartBash(":", folder.Path, EnvironmentVariables(), _ => { });
    await Assert.ThrowsAsync<IOException>(() => call.WaitForExitAsync().WaitAsync(Deadline));
    await chat.KillAllAsync().WaitAsync(Deadline);
  }

  private static UnixChatProcesses NewChat() => new(Bash, SupervisorStartInfo);

  private static ProcessStartInfo SupervisorStartInfo() {
    if (OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("URD_TEST_LINUX_APP") is { } app) {
      ProcessStartInfo supervisor = UnixChatProcesses.SupervisorStartInfo(Path.GetFullPath(app));
      Assert.Equal("Urd.ShellSupervisor", Path.GetFileName(supervisor.FileName));
      return supervisor;
    }
    string appHost = System.IO.Path.Combine(AppContext.BaseDirectory, "Urd.Server");
    if (OperatingSystem.IsLinux() && File.Exists(appHost))
      return new ProcessStartInfo(appHost);
    var info = new ProcessStartInfo(Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", "dotnet")));
    info.ArgumentList.Add(typeof(Urd.Server.Program).Assembly.Location);
    return info;
  }

  private static Dictionary<string, string> EnvironmentVariables() => new() { ["PATH"] = "/usr/bin:/bin" };

  private static bool IsPresent(int pid) {
    if (OperatingSystem.IsLinux())
      return Directory.Exists($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}");
    try {
      using var process = Process.GetProcessById(pid);
      return !process.HasExited;
    } catch (ArgumentException) {
      return false;
    }
  }

  private static async Task WaitUntilAsync(Func<bool> condition) {
    using var timeout = new CancellationTokenSource(Deadline);
    while (!condition())
      await Task.Delay(10, timeout.Token);
  }

  private sealed class UnixShellTestFolder : IDisposable {
    private readonly string root = Directory.CreateTempSubdirectory("urd-unix-shell-").FullName;
    public string Path { get; }

    public UnixShellTestFolder() => Path = Directory.CreateDirectory(System.IO.Path.Combine(ToolPaths.Resolve(root, root), "sp ace ☃")).FullName;

    public async Task<int> ReadPidAsync(string file) {
      string fullPath = System.IO.Path.Combine(Path, file);
      int pid = 0;
      await WaitUntilAsync(() => File.Exists(fullPath) &&
          int.TryParse(File.ReadAllText(fullPath), CultureInfo.InvariantCulture, out pid) && pid > 1);
      return pid;
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
  }
}
