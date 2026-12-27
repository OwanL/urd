using System.Collections;
using System.Collections.Concurrent;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

// The shell adapter owns cancellation, visible tail/spill output and completed-call handoff.
[SupportedOSPlatform("windows10.0")]
public sealed class BashToolTests {
  private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);

  [Theory]
  [InlineData(0)]
  [InlineData(7)]
  public async Task ShortOutputUsesSuppliedEnvironmentAndReturnsTheExitStatus(int exitCode) {
    if (!OperatingSystem.IsWindowsVersionAtLeast(10))
      return;
    string directory = Directory.CreateTempSubdirectory("urd-bash-tool-").FullName;
    try {
      var bash = new GitBash();
      await using var processes = new ChatProcesses(bash);
      Dictionary<string, string> environment = ShellEnvironment();
      environment["URD_TEST"] = "supplied ☃";
      var tool = new BashTool(processes, environment);
      ToolOutput result = await tool.RunAsync(Arguments($"printf '%s\\n' \"$URD_TEST\"; printf error >&2; pwd; exit {exitCode}"),
          Context(directory), CancellationToken.None).WaitAsync(Deadline);
      Assert.Equal(exitCode != 0, result.IsError);
      Assert.Contains("supplied ☃", result.Text, StringComparison.Ordinal);
      Assert.Contains("error", result.Text, StringComparison.Ordinal);
      Assert.Contains(Path.GetFileName(directory), result.Text, StringComparison.Ordinal);
      JsonElement details = result.Details!.Value;
      Assert.Equal(exitCode, details.GetProperty("exitCode").GetInt32());
      Assert.True(details.GetProperty("durationMs").GetInt64() >= 0);
      Assert.Equal(JsonValueKind.Null, details.GetProperty("fullOutputPath").ValueKind);
      Assert.False(tool.ParametersSchema.GetProperty("properties").TryGetProperty("background", out _));
    } finally {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public async Task LargeShellOutputDoesNotPublishProgressAndPreservesTheFinalResult() {
    if (!OperatingSystem.IsWindowsVersionAtLeast(10))
      return;
    string directory = Directory.CreateTempSubdirectory("urd-bash-progress-").FullName;
    string? spill = null;
    try {
      var bash = new GitBash();
      await using var processes = new ChatProcesses(bash);
      var tool = new BashTool(processes, ShellEnvironment());
      var progress = new ConcurrentQueue<ToolOutput>();
      ToolOutput result = await tool.RunAsync(
          Arguments("printf '☃%.0s' {1..40000}; sleep 0.11; printf 'end'"),
          Context(directory, progress.Enqueue), CancellationToken.None).WaitAsync(Deadline);

      spill = result.Details!.Value.GetProperty("fullOutputPath").GetString();
      Assert.False(result.IsError);
      Assert.Empty(progress);
      Assert.NotNull(spill);
      Assert.True(result.Details.Value.GetProperty("truncation").GetProperty("truncated").GetBoolean());
      Assert.Contains("end", result.Text, StringComparison.Ordinal);
      Assert.Equal(string.Concat(Enumerable.Repeat("☃", 40000)) + "end", await File.ReadAllTextAsync(spill));
    } finally {
      if (spill is not null)
        File.Delete(spill);
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public void OutputClosingAfterThePeekPreservesBytesAlreadyRead() {
    using var pipe = new MemoryStream("abc"u8.ToArray());
    using var received = new MemoryStream();
    ShellProcess.DrainAvailableOutput(pipe, available: 5, new byte[2], bytes => received.Write(bytes.Span));
    Assert.Equal("abc"u8.ToArray(), received.ToArray());
  }

  [Theory]
  [InlineData(null, 120, false)]
  [InlineData(600d, 600, false)]
  [InlineData(null, 120, true)]
  public async Task LivelyOutputStopsWithoutPreventingTheNextCommandOrChatCleanup(double? timeout, int expectedSeconds, bool cancel) {
    if (!OperatingSystem.IsWindowsVersionAtLeast(10))
      return;
    string directory = Directory.CreateTempSubdirectory("urd-bash-timeout-").FullName;
    try {
      var bash = new GitBash();
      await using var processes = new ChatProcesses(bash);
      var clock = new ManualProviderClock();
      var command = new BashCommand(processes, ShellEnvironment(), clock);
      using var cancellation = new CancellationTokenSource();
      Task<ToolOutput> running = command.RunAsync(
          Arguments("printf 'alive\\n'; : > started; while :; do printf 'alive\\n'; sleep 0.05; done", timeout),
          Context(directory), cancellation.Token);
      await WaitForFileAsync(Path.Combine(directory, "started"));
      TimeSpan deadline = TimeSpan.FromSeconds(expectedSeconds);
      Assert.Equal(deadline, await clock.NextDelayAsync());
      if (cancel) {
        await cancellation.CancelAsync();
        var stopped = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(Deadline));
        Assert.Equal(cancellation.Token, stopped.CancellationToken);
      } else {
        clock.Advance(deadline);
        ToolOutput timedOut = await running.WaitAsync(Deadline);
        Assert.True(timedOut.IsError);
        Assert.Contains("alive", timedOut.Text, StringComparison.Ordinal);
        Assert.Contains($"Command timed out after {expectedSeconds} seconds", timedOut.Text, StringComparison.Ordinal);
        Assert.True(timedOut.Details!.Value.GetProperty("timedOut").GetBoolean());
      }

      ToolOutput next = await command.RunAsync(Arguments("printf 'next command'"),
          Context(directory), CancellationToken.None).WaitAsync(Deadline);
      Assert.False(next.IsError);
      Assert.Equal("next command", next.Text);
      await processes.KillAllAsync().WaitAsync(Deadline);
    } finally {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task OversizedOutputKeepsTheTailAndACompleteReadableSpill(bool singleLine) {
    if (!OperatingSystem.IsWindowsVersionAtLeast(10))
      return;
    string directory = Directory.CreateTempSubdirectory("urd-bash-spill-test-").FullName;
    string? spill = null;
    try {
      var bash = new GitBash();
      await using var processes = new ChatProcesses(bash);
      var tool = new BashTool(processes, ShellEnvironment());
      string command = singleLine ? "printf '☃%.0s' {1..40000}"
          : "for ((i=0; i<5000; i++)); do printf '☃-%04d\\n' \"$i\"; done";
      ToolOutput result = await tool.RunAsync(Arguments(command), Context(directory), CancellationToken.None).WaitAsync(Deadline);
      JsonElement details = result.Details!.Value;
      spill = details.GetProperty("fullOutputPath").GetString();
      Assert.False(result.IsError);
      Assert.NotNull(spill);
      Assert.StartsWith(Path.GetTempPath(), spill, StringComparison.OrdinalIgnoreCase);
      Assert.Contains(spill, result.Text, StringComparison.Ordinal);
      JsonElement truncation = details.GetProperty("truncation");
      Assert.True(truncation.GetProperty("truncated").GetBoolean());
      Assert.True(truncation.GetProperty("outputBytes").GetInt32() <= 50 * 1024);
      Assert.True(truncation.GetProperty("outputLines").GetInt32() <= 2000);
      string full = await File.ReadAllTextAsync(spill, new UTF8Encoding(false, true));
      Assert.Equal(singleLine ? string.Concat(Enumerable.Repeat("☃", 40000))
          : string.Concat(Enumerable.Range(0, 5000).Select(index => $"☃-{index:D4}\n")), full);
      Assert.DoesNotContain("\uFFFD", result.Text, StringComparison.Ordinal);
      Assert.Equal(singleLine, truncation.GetProperty("lastLinePartial").GetBoolean());
      if (!singleLine) {
        Assert.StartsWith("☃-3000\n", result.Text, StringComparison.Ordinal);
        Assert.Contains("☃-4999", result.Text, StringComparison.Ordinal);
      }
    } finally {
      if (spill is not null)
        File.Delete(spill);
      Directory.Delete(directory, recursive: true);
    }
  }

  private static async Task WaitForFileAsync(string path) {
    using var deadline = new CancellationTokenSource(Deadline);
    while (!File.Exists(path))
      await Task.Delay(10, deadline.Token);
  }

  private static JsonElement Arguments(string command, double? timeout = null) => timeout is { } seconds
      ? JsonSerializer.SerializeToElement(new { command, timeoutSeconds = seconds })
      : JsonSerializer.SerializeToElement(new { command });

  private static ToolContext Context(string directory, Action<ToolOutput>? progress = null) =>
      new(directory, Guid.NewGuid(), "owned-test-call", false, progress ?? (_ => { }));

  private static Dictionary<string, string> ShellEnvironment() => Environment.GetEnvironmentVariables()
      .Cast<DictionaryEntry>()
      .Where(entry => !((string)entry.Key).StartsWith('=') && (string)entry.Key is not "BASH_ENV" and not "ENV")
      .ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!, StringComparer.OrdinalIgnoreCase);
}
