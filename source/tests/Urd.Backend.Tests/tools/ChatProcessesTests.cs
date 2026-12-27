using System.Collections;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

// Real Windows ownership checks use only children and temporary files created by these tests.
[SupportedOSPlatform("windows10.0")]
public sealed class ChatProcessesTests {
  private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);

  [Fact]
  public async Task ChatSuppliesItsSessionWithoutChangingTheSharedEnvironment() {
    if (!OperatingSystem.IsWindowsVersionAtLeast(10))
      return;
    var environment = ShellEnvironment();
    environment["URD_SESSION_ID"] = "inherited";
    var id = Guid.NewGuid();
    await using var chat = new ChatProcesses(new GitBash(), id);
    using var output = new MemoryStream();
    await using var call = chat.StartBash("printf '%s' \"$URD_SESSION_ID\"", Path.GetTempPath(), environment,
        bytes => output.Write(bytes.Span));
    Assert.Equal(0, await call.WaitForExitAsync().WaitAsync(Deadline));
    Assert.Equal(id.ToString("D"), Encoding.UTF8.GetString(output.ToArray()));
    Assert.Equal("inherited", environment["URD_SESSION_ID"]);
  }

  [Fact]
  public async Task ShellExitPreservesItsPipeHoldingChildUntilChatShutdown() {
    if (!OperatingSystem.IsWindowsVersionAtLeast(10))
      return;
    string temporary = Directory.CreateTempSubdirectory("urd-shell-").FullName;
    string directory = Directory.CreateDirectory(Path.Combine(temporary, "sp ace ☃")).FullName;
    try {
      await using var chat = new ChatProcesses(new GitBash());
      using var output = new MemoryStream();
      Dictionary<string, string> environment = ShellEnvironment();
      environment["URD_TEST"] = "supplied ☃ value";
      await using IShellProcess call = chat.StartBash("""
          if shopt -q login_shell; then exit 90; fi
          printf '%s\n' '☃ "quoted" \tail\' "$URD_TEST"
          pwd
          sleep 60 & child=$!
          cat /proc/$child/winpid > survivor.pid
          exit 3
          """, directory, environment, bytes => output.Write(bytes.Span));
      Assert.Equal(3, await call.WaitForExitAsync().WaitAsync(Deadline));
      string text = Encoding.UTF8.GetString(output.ToArray());
      Assert.Contains("☃ \"quoted\" \\tail\\", text, StringComparison.Ordinal);
      Assert.Contains("supplied ☃ value", text, StringComparison.Ordinal);
      Assert.Contains("sp ace ☃", text, StringComparison.Ordinal);
      using Process survivor = OpenChild(Path.Combine(directory, "survivor.pid"));
      call.KeepBackgroundProcesses();
      await call.DisposeAsync();
      Assert.False(survivor.HasExited);

      // A second call must nest under the same chat without owning the first call's child.
      await using var sibling = chat.StartBash("sleep 60", directory, environment, _ => { });
      Assert.True(await sibling.CancelAsync().WaitAsync(Deadline));
      Assert.False(survivor.HasExited);
      await chat.KillAllAsync().WaitAsync(Deadline);
      await survivor.WaitForExitAsync().WaitAsync(Deadline);
      Assert.Throws<ObjectDisposedException>(() => chat.StartBash(":", directory, environment, _ => { }));
    } finally {
      Directory.Delete(temporary, recursive: true);
    }
  }

  [Fact]
  public async Task CancellationJoinsSlowOutputAfterTheShellHasExited() {
    if (!OperatingSystem.IsWindowsVersionAtLeast(10))
      return;
    await using var chat = new ChatProcesses(new GitBash());
    var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var releaseOutput = new ManualResetEventSlim();
    Dictionary<string, string> environment = ShellEnvironment();
    await using IShellProcess call = chat.StartBash("printf ready; sleep 60", Path.GetTempPath(), environment, _ => {
      reading.TrySetResult();
      releaseOutput.Wait(Deadline + Deadline);
    });
    try {
      await reading.Task.WaitAsync(Deadline);
      Task stopping = call.CancelAsync();
      // Keep the real output callback in flight past the Windows job termination deadline.
      Task slowOutput = Task.Delay(TimeSpan.FromSeconds(12));
      Assert.Same(slowOutput, await Task.WhenAny(stopping, slowOutput));
      releaseOutput.Set();
      await stopping.WaitAsync(Deadline);
    } finally {
      releaseOutput.Set();
    }

    await using IShellProcess next = chat.StartBash("exit 0", Path.GetTempPath(), environment, _ => { });
    Assert.Equal(0, await next.WaitForExitAsync().WaitAsync(Deadline));
  }

  private static Dictionary<string, string> ShellEnvironment() => Environment.GetEnvironmentVariables()
      .Cast<DictionaryEntry>()
      .Where(entry => !((string)entry.Key).StartsWith('=') && (string)entry.Key is not "BASH_ENV" and not "ENV")
      .ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!, StringComparer.OrdinalIgnoreCase);

  private static Process OpenChild(string path) {
    Process child = Process.GetProcessById(int.Parse(File.ReadAllText(path).Trim(), System.Globalization.CultureInfo.InvariantCulture));
    _ = child.Handle; // Keep this process identity, rather than later observing a reused PID.
    return child;
  }

}
