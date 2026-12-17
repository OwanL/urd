using System.Globalization;
using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.Providers;
using Urd.Core.Sessions;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class ServerErrorLogTests {
  [Fact]
  public async Task StartupLogsOnlyRedactedFactsForUncertainDispatch() {
    using var database = new TemporaryDatabase();
    var options = RunningServer.OptionsForIsolatedWorkspace(database);
    Guid sessionId = Guid.NewGuid();
    using (var store = TestProfileSecrets.Open(database.Path)) {
      store.Sessions.CreatePrimary(sessionId);
      store.PromptQueue.Enqueue(sessionId, new(Guid.NewGuid(), 0, "private-prompt", TestLlmSelection.Default));
    }
    database.Execute("""
        CREATE TRIGGER fail_dispatch BEFORE UPDATE OF admission ON prompt_queue
        WHEN NEW.admission = 1 BEGIN SELECT RAISE(ABORT, 'private-message'); END;
        """); // raw-sql: fail scheduled admission during startup
    string path = Path.Combine(options.DataRoot, "errors.jsonl");
    await using var server = new RunningServer(options);
    await server.WaitForReadyAsync();
    using var deadline = new CancellationTokenSource(TestAsync.TestTimeout);
    string? line = null;
    while (line is null) {
      try {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        long length = stream.Length;
        Assert.InRange(length, 0L, 1024L * 1024);
        using var reader = new StreamReader(stream);
        string contents = await reader.ReadToEndAsync(deadline.Token);
        if (contents.EndsWith('\n'))
          line = contents;
      } catch (FileNotFoundException) {
        // The startup writer may not have created the log yet.
      }
      if (line is null)
        await Task.Delay(10, deadline.Token);
    }
    Assert.DoesNotContain("private-", line);
    Assert.DoesNotContain(options.DataRoot, line);
    using var entry = JsonDocument.Parse(line);
    Assert.Equal("prompt-dispatch-uncertain", entry.RootElement.GetProperty("event").GetString());
    var details = entry.RootElement.GetProperty("details");
    Assert.Equal(sessionId, details.GetProperty("sessionId").GetGuid());
    Assert.Equal(typeof(SessionManager).Module.ModuleVersionId, details.GetProperty("build").GetGuid());
    Assert.Equal("scheduled-dispatch", details.GetProperty("stage").GetString());
    Assert.Equal("fenceSession", details.GetProperty("disposition").GetString());
    Assert.Equal("SqliteException", details.GetProperty("exceptionType").GetString());
    Assert.InRange(details.GetProperty("methods").GetArrayLength(), 0, 5);
  }

  [Fact]
  public void CloseDuringRecordSerializationPreventsCreatingOrUpdatingTheLog() {
    using var dataRoot = new TemporaryDataRoot();
    var log = new ServerErrorLog(dataRoot.Path);

    IEnumerable<string> Details() {
      log.Close();
      yield return "late";
    }

    log.Write("late", Details());

    string path = Path.Combine(dataRoot.Path, "errors.jsonl");
    Assert.False(File.Exists(path));

    var nextLog = new ServerErrorLog(dataRoot.Path);
    nextLog.Write("current", new { value = "current" });
    log.Write("stale", new { value = "stale" });

    Assert.Equal("current", ReadEvent(path));
  }

  [Fact]
  public void WritesStructuredCamelCaseJsonLines() {
    using var dataRoot = new TemporaryDataRoot();
    var log = new ServerErrorLog(dataRoot.Path);

    log.Write("request-failed", new ErrorDetails(3, "connection lost"));

    string path = Path.Combine(dataRoot.Path, "errors.jsonl");
    using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
    JsonElement entry = document.RootElement;
    Assert.Equal("request-failed", entry.GetProperty("event").GetString());
    Assert.True(DateTimeOffset.TryParse(entry.GetProperty("timestamp").GetString(),
        CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset timestamp));
    Assert.Equal(TimeSpan.Zero, timestamp.Offset);
    JsonElement details = entry.GetProperty("details");
    Assert.Equal(3, details.GetProperty("retryCount").GetInt32());
    Assert.Equal("connection lost", details.GetProperty("failureMessage").GetString());
    Assert.False(details.TryGetProperty("RetryCount", out _));
  }

  [Fact]
  public void RotatesWithinTheByteLimitAndKeepsOnePreviousGeneration() {
    using var dataRoot = new TemporaryDataRoot();
    const int maximumBytes = 180;
    var log = new ServerErrorLog(dataRoot.Path, maximumBytes);

    log.Write("first", new { value = new string('x', 48) });
    log.Write("second", new { value = new string('x', 48) });
    log.Write("third", new { value = new string('x', 48) });

    string currentPath = Path.Combine(dataRoot.Path, "errors.jsonl");
    string previousPath = Path.Combine(dataRoot.Path, "errors.previous.jsonl");
    Assert.True(new FileInfo(currentPath).Length <= maximumBytes);
    Assert.True(new FileInfo(previousPath).Length <= maximumBytes);
    Assert.Equal("third", ReadEvent(currentPath));
    Assert.Equal("second", ReadEvent(previousPath));
  }

  [Fact]
  public void SkipsRecordsThatCannotFitInAnEmptyFile() {
    using var dataRoot = new TemporaryDataRoot();
    var log = new ServerErrorLog(dataRoot.Path, maximumBytes: 64);

    log.Write("oversized", new { value = new string('x', 100) });

    Assert.False(File.Exists(Path.Combine(dataRoot.Path, "errors.jsonl")));
  }

  [Fact]
  public void ConcurrentWritesRemainCompleteAndDistinct() {
    using var dataRoot = new TemporaryDataRoot();
    var log = new ServerErrorLog(dataRoot.Path, maximumBytes: 64 * 1024);

    Parallel.For(0, 64, index => log.Write("concurrent", new { index }));

    string[] lines = File.ReadAllLines(Path.Combine(dataRoot.Path, "errors.jsonl"));
    int[] indices = lines.Select(line => {
      using JsonDocument entry = JsonDocument.Parse(line);
      Assert.Equal("concurrent", entry.RootElement.GetProperty("event").GetString());
      return entry.RootElement.GetProperty("details").GetProperty("index").GetInt32();
    }).ToArray();
    Assert.Equal(64, indices.Length);
    Assert.Equal(Enumerable.Range(0, 64), indices.Order());
  }

  [Fact]
  public void UnavailableDataRootDoesNotThrow() {
    using var dataRoot = new TemporaryDataRoot();
    string blockedRoot = Path.Combine(dataRoot.Path, "not-a-directory");
    File.WriteAllText(blockedRoot, "block directory creation");
    var log = new ServerErrorLog(blockedRoot);

    log.Write("request-failed", new { reason = "unavailable" });

    Assert.Equal("block directory creation", File.ReadAllText(blockedRoot));
  }

  [Fact]
  public async Task DirectRecoveryCanReachTheLogBeforeAnEarlierQueuedSizeFailure() {
    using var dataRoot = new TemporaryDataRoot();
    var log = new ServerErrorLog(dataRoot.Path, maximumBytes: 850);
    bool writerTimedOut = false;
    using var release = new ManualResetEventSlim();
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var diagnostics = new ResponseDiagnostics((name, diagnostic, timestamp) => {
      if (diagnostic is ProviderDiagnostic { CompletedOutputLimit: not null }) {
        entered.SetResult();
        writerTimedOut = !release.Wait(TestAsync.TestTimeout);
      }
      log.Write(name, diagnostic, timestamp);
    });
    var failure = SizeFailure(1);
    var recovery = failure with { CompletedOutputLimit = null, Recovery = ProviderRecovery.HttpsRetrySucceeded };
    string path = Path.Combine(dataRoot.Path, "errors.jsonl");
    try {
      diagnostics.Report(failure);
      await entered.Task.WaitAsync(TestAsync.TestTimeout);
      diagnostics.Report(recovery);
      Assert.Equal("provider-recovery", ReadEvent(path));
    } finally {
      release.Set();
      await diagnostics.DrainAsync().WaitAsync(TestAsync.TestTimeout);
    }
    Assert.False(writerTimedOut);
    Assert.Equal("provider-failure", ReadEvent(path));
    Assert.Equal("provider-recovery", ReadEvent(Path.Combine(dataRoot.Path, "errors.previous.jsonl")));
  }

  [Fact]
  public async Task SlowStreamLogsWarningAndProgressWithoutClassifyingEitherAsFailure() {
    using var root = new TemporaryDataRoot();
    var diagnostics = new ResponseDiagnostics(new ServerErrorLog(root.Path).Write);
    Guid usageId = Guid.NewGuid();
    var warning = new ProviderDiagnostic(ProviderRoute.ChatGpt, Guid.NewGuid(), null, "https", "stream-slow",
        null, 200, null, null, null, null, null) {
      StreamActivity = new(usageId, 120_100, 60, 100, 25, 700, 24, 0, 1, null, 0, null, 120_000)
    };
    diagnostics.Report(warning);
    diagnostics.Report(warning with { Stage = "stream-progress-resumed" });
    await diagnostics.DrainAsync().WaitAsync(TestAsync.TestTimeout);
    string[] lines = await File.ReadAllLinesAsync(Path.Combine(root.Path, "errors.jsonl"));
    Assert.Collection(lines,
        line => Assert.Contains("\"event\":\"provider-warning\"", line, StringComparison.Ordinal),
        line => Assert.Contains("\"event\":\"provider-recovery\"", line, StringComparison.Ordinal));
    Assert.All(lines, line => {
      using var entry = JsonDocument.Parse(line);
      var details = entry.RootElement.GetProperty("details");
      Assert.Equal(JsonValueKind.Null, details.GetProperty("failure").ValueKind);
      Assert.Equal(usageId, details.GetProperty("streamActivity").GetProperty("usageId").GetGuid());
    });
  }

  [Fact]
  public async Task ArgumentReasonsOnlyAppearOnTheRejectedRecords() {
    using var root = new TemporaryDataRoot();
    var log = new ServerErrorLog(root.Path);
    var diagnostics = new ResponseDiagnostics(log.Write);
    var failure = SizeFailure(0) with { CompletedOutputLimit = null };
    diagnostics.Report(failure);
    diagnostics.Report(failure with { ArgumentRejection = ProviderArgumentRejection.MissingArguments });
    diagnostics.Report(Guid.Empty, ToolArgumentRejection.BackgroundOptionNotBoolean);
    await diagnostics.DrainAsync().WaitAsync(TestAsync.TestTimeout);
    string[] rows = await File.ReadAllLinesAsync(Path.Combine(root.Path, "errors.jsonl"));
    Assert.Equal(3, rows.Length);
    Assert.DoesNotContain("argumentRejection", rows[0], StringComparison.Ordinal);
    Assert.Contains("\"event\":\"provider-failure\"", rows[1], StringComparison.Ordinal);
    Assert.Contains("\"argumentRejection\":\"missingArguments\"", rows[1], StringComparison.Ordinal);
    Assert.Contains("\"event\":\"tool-rejected\"", rows[2], StringComparison.Ordinal);
    Assert.Contains("\"reason\":\"backgroundOptionNotBoolean\"", rows[2], StringComparison.Ordinal);
  }

  [Fact]
  public async Task FullAndClosedQueueSkipSizeAndArgumentRecordsWithoutBlockingOrRetrying() {
    using var release = new ManualResetEventSlim();
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var rejection = SizeFailure(0) with {
      CompletedOutputLimit = null, ArgumentRejection = ProviderArgumentRejection.MissingArguments
    };
    var writes = new List<int>();
    var context = new AsyncLocal<string> { Value = "startup" };
    string? observed = null;
    bool writerTimedOut = false;
    var diagnostics = new ResponseDiagnostics((_, diagnostic, _) => {
      observed = context.Value;
      int index = (diagnostic as ProviderDiagnostic)?.CompletedOutputLimit?.ItemIndex ?? -1;
      writes.Add(index);
      if (index == 0) {
        entered.SetResult();
        writerTimedOut = !release.Wait(TestAsync.TestTimeout);
        throw new InvalidOperationException();
      }
    });
    context.Value = "producer";
    try {
      diagnostics.Report(SizeFailure(0));
      await entered.Task.WaitAsync(TestAsync.TestTimeout);
      for (int i = 1; i <= 100; i++)
        diagnostics.Report(SizeFailure(i));
      diagnostics.Report(rejection);
      diagnostics.Report(Guid.Empty, ToolArgumentRejection.BackgroundOptionNotBoolean);
      Task drain = diagnostics.DrainAsync();
      Assert.False(drain.IsCompleted);
    } finally {
      release.Set();
      await diagnostics.DrainAsync().WaitAsync(TestAsync.TestTimeout);
    }
    diagnostics.Report(SizeFailure(101));
    diagnostics.Report(rejection);
    diagnostics.Report(Guid.Empty, ToolArgumentRejection.BackgroundOptionNotBoolean);
    await diagnostics.DrainAsync().WaitAsync(TestAsync.TestTimeout);
    Assert.False(writerTimedOut);
    Assert.Null(observed);
    Assert.Equal(Enumerable.Range(0, 17), writes);
  }

  private static ProviderDiagnostic SizeFailure(int index) => new(ProviderRoute.Custom, Guid.Empty, null,
      "https", "stream", ProviderFailure.InvalidProviderResponse, null, null, null, null, null, null) {
    CompletedOutputLimit = new("output-item-done", "reasoning", index, 123, 456, 400)
  };

  private static string? ReadEvent(string path) {
    using JsonDocument entry = JsonDocument.Parse(File.ReadAllText(path));
    return entry.RootElement.GetProperty("event").GetString();
  }

  private sealed record ErrorDetails(int RetryCount, string FailureMessage);

  private sealed class TemporaryDataRoot : IDisposable {
    internal string Path { get; } = Directory.CreateTempSubdirectory("urd-error-log-").FullName;

    public void Dispose() => Directory.Delete(Path, recursive: true);
  }
}
