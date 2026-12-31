using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.Tools;
using Xunit;
using static Urd.Backend.Tests.Support.ScriptedResponses;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Execution;

public sealed class ToolExecutionTests {
  [Fact]
  public async Task ParallelToolErrorDoesNotPreventSiblingsAndResultsRemainInCallOrder() {
    int invoked = 0;
    var secondEntered = Signal();
    var firstRelease = Signal();
    AIFunction count = AIFunctionFactory.Create(async (int amount, CancellationToken cancellation) => {
      Interlocked.Increment(ref invoked);
      if (amount == 1) {
        await firstRelease.Task.WaitAsync(cancellation);
        throw new InvalidOperationException("Invalid command.");
      }
      secondEntered.TrySetResult();
      return amount;
    }, name: "count");
    int requests = 0;
    var client = new ScriptedChatClient(token => Interlocked.Increment(ref requests) == 1
        ? ToolBatch(token,
            new("first", "count", new Dictionary<string, object?> { ["amount"] = 1 }),
            new("second", "count", new Dictionary<string, object?> { ["amount"] = 2 }))
        : Complete(token));
    await using var fixture = new ExecutionFixture(client, tools: [count]);
    Guid executionId = await fixture.StartExecutionAsync("go");
    Task<SessionExecutionResult> settlement = fixture.Session.WaitForExecutionFinishAsync(executionId);
    try {
      // The second invocation must start while the first is held; no provider continuation may escape.
      await secondEntered.Task.WaitAsync(TestTimeout);
      Assert.Equal(2, Volatile.Read(ref invoked));
      Assert.False(settlement.IsCompleted);
      Assert.Equal(1, client.Calls);
    } finally {
      firstRelease.TrySetResult();
      await settlement.WaitAsync(TestTimeout);
    }

    Assert.Equal(ExecutionOutcome.Completed, (await settlement).Outcome);
    Assert.Equal(2, invoked);
    Assert.Equal(2, client.Calls);
    Assert.All(client.Options, options => {
      AIFunctionDeclaration declaration = Assert.IsAssignableFrom<AIFunctionDeclaration>(
          Assert.Single(options!.Tools!, tool => tool.Name == count.Name));
      Assert.False(declaration is AIFunction);
      Assert.Equal("boolean", declaration.JsonSchema.GetProperty("properties").GetProperty("background").GetProperty("type").GetString());
      Assert.Equal(count.JsonSchema.GetProperty("properties").GetProperty("amount").GetRawText(),
          declaration.JsonSchema.GetProperty("properties").GetProperty("amount").GetRawText());
    });
    FunctionResultContent[] results = client.LastRequest.SelectMany(message => message.Contents)
        .OfType<FunctionResultContent>().ToArray();
    Assert.Equal(2, results.Length);
    Assert.Equal("first", results[0].CallId);
    Assert.Contains("Invalid command.", Assert.IsType<string>(results[0].Result));
    Assert.Equal("second", results[1].CallId);
    Assert.Equal("2", Assert.IsType<string>(results[1].Result));
    List<StoredTool> tools = StoredTools.Read(fixture.Database);
    Assert.Single(tools, tool => tool.Outcome == ExecutionOutcome.Failed);
    Assert.Equal(2, tools.Count(tool => tool.ResultJson is not null));
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task IndividualStopOwnsCleanupAndDoesNotReplaceAnOrdinaryResult(bool background) {
    var targetEntered = Signal();
    var siblingEntered = Signal();
    var siblingRelease = Signal();
    var callbackEntered = Signal();
    var invocationExited = Signal();
    using var callbackRelease = new ManualResetEventSlim();
    CancellationToken siblingToken = default;
    string basename = new('x', 150);
    var tool = new TestAgentTool("read", async (_, context, cancellation) => {
      if (context.CallId == "sibling") {
        siblingToken = cancellation;
        siblingEntered.TrySetResult();
        await siblingRelease.Task;
        if (background)
          throw new IOException("ordinary tool failure");
        return new ToolOutput("ordinary tool result", []);
      }
      // Leave the callback registered with the invoking token's owner. The tool can exit first.
      cancellation.Register(() => {
        callbackEntered.TrySetResult();
        if (!callbackRelease.Wait(TestTimeout))
          throw new TimeoutException("The test did not release the tool's cancellation callback.");
      });
      try {
        Task wait = Task.Delay(Timeout.InfiniteTimeSpan, cancellation);
        targetEntered.TrySetResult();
        await wait;
        return new ToolOutput("not cancelled", []);
      } finally {
        invocationExited.TrySetResult();
      }
    });
    int requests = 0;
    var client = new ScriptedChatClient(token => Interlocked.Increment(ref requests) == 1
        ? ToolBatch(token, new("target", "read", new Dictionary<string, object?> {
          ["path"] = "not-in-live-label/" + basename, ["background"] = background
        }), new("sibling", "read", null))
        : Complete(token));
    await using var fixture = new ExecutionFixture(client, tools: [tool]);
    Guid run = await fixture.StartExecutionAsync("go");
    Task<SessionExecutionResult> settlement = fixture.Session.WaitForExecutionFinishAsync(run);
    string stoppedText;
    try {
      await Task.WhenAll(targetEntered.Task, siblingEntered.Task).WaitAsync(TestTimeout);
      SessionExecution execution;
      using (await fixture.Session.LockAsync())
        execution = fixture.Session.CurrentExecution!;
      ActiveToolCall target = Assert.Single(execution.ReadActivityCalls(1, out int extra));
      Assert.Equal(1, extra);
      Assert.Equal("target", target.CallId);
      Assert.Equal("read", target.Name);
      Assert.Equal(background, target.IsBackground);
      Assert.Equal(basename[..119] + "…", target.Label);
      Assert.True(target.CanCancel);
      Assert.False(target.Stopping);
      Assert.False(execution.RequestCancelCall(Guid.NewGuid(), target.CallId));
      Assert.True(execution.RequestCancelCall(target.RequestId, target.CallId));
      await Task.WhenAll(callbackEntered.Task, invocationExited.Task).WaitAsync(TestTimeout);
      Assert.True(Assert.Single(execution.ReadActivityCalls(1, out _)).Stopping);
      Assert.False(siblingToken.IsCancellationRequested);
      Assert.Null(Assert.Single(StoredTools.Read(fixture.Database), call => call.CallId == "target").ResultJson);

      callbackRelease.Set();
      using var deadline = new CancellationTokenSource(TestTimeout);
      while (execution.HasActiveCall(target.RequestId, target.CallId))
        await Task.Delay(10, deadline.Token);
      Assert.False(execution.RequestCancelCall(target.RequestId, target.CallId));
      StoredTool saved = Assert.Single(StoredTools.Read(fixture.Database), call => call.CallId == "target");
      Assert.Equal(target.RequestId, saved.RequestId);
      Assert.Equal(ExecutionOutcome.Cancelled, saved.Outcome);
      using var json = JsonDocument.Parse(saved.ResultJson!);
      stoppedText = json.RootElement.GetProperty("text").GetString()!;
      Assert.Matches(@"^The user stopped this tool call after it ran for \d+\.\d seconds\.$", stoppedText);
      Assert.True(json.RootElement.GetProperty("isError").GetBoolean());

      // An accepted stop does not overwrite an invocation that finishes without observing it.
      Assert.True(execution.RequestCancelCall(target.RequestId, "sibling"));
      Assert.True(siblingToken.IsCancellationRequested);
    } finally {
      callbackRelease.Set();
      siblingRelease.TrySetResult();
    }

    Assert.Equal(ExecutionOutcome.Completed, (await settlement.WaitAsync(TestTimeout)).Outcome);
    StoredTool sibling = Assert.Single(StoredTools.Read(fixture.Database), call => call.CallId == "sibling");
    Assert.Equal(background ? ExecutionOutcome.Failed : ExecutionOutcome.Completed, sibling.Outcome);
    Assert.Contains(background ? "ordinary tool failure" : "ordinary tool result", sibling.ResultJson!, StringComparison.Ordinal);
    if (background) {
      ChatMessage completion = Assert.Single(client.Requests.SelectMany(messages => messages), message =>
          message.Text.StartsWith("read#1 cancelled:\n", StringComparison.Ordinal));
      Assert.Equal(ChatRole.User, completion.Role);
      Assert.Contains(stoppedText, completion.Text, StringComparison.Ordinal);
    } else {
      FunctionResultContent direct = Assert.Single(client.LastRequest.SelectMany(message => message.Contents)
          .OfType<FunctionResultContent>(), result => result.CallId == "target");
      Assert.Equal(stoppedText, direct.Result);
    }
  }

  [Theory]
  [InlineData("start")]
  [InlineData("save")]
  [InlineData("encoding")]
  [InlineData("cleanup")]
  public async Task HarnessFailureJoinsLaunchedSiblingsBeforeFencing(string failurePoint) {
    var database = new TemporaryDatabase();
    UrdStore store = TestStore.Open(database);
    var firstEntered = Signal();
    var firstRelease = Signal();
    var failureReached = Signal();
    var tool = new TestAgentTool("effect", async (_, context, cancellation) => {
      if (context.CallId == "first") {
        using var stopped = cancellation.Register(() => failureReached.TrySetResult());
        firstEntered.TrySetResult();
        // Hold owned work independently of sibling-failure cancellation.
        await firstRelease.Task;
        return new ToolOutput("first saved", []);
      }
      if (failurePoint == "cleanup")
        throw new ToolCleanupException("Injected cleanup failure.", new IOException("unfinished cleanup"));
      if (failurePoint != "encoding")
        return new ToolOutput("second", []);
      var invalid = JsonDocument.Parse("{}");
      JsonElement details = invalid.RootElement;
      invalid.Dispose();
      return new ToolOutput("invalid encoding", [], details);
    });
    if (failurePoint is "start" or "save") {
      string column = failurePoint == "start" ? "started" : "result_json";
      database.Execute($"""
        CREATE TRIGGER reject_second AFTER UPDATE OF {column} ON execution_tools
        WHEN NEW.call_id = 'second'
        BEGIN SELECT RAISE(ABORT, 'Injected tool failure'); END;
        """);
    }
    var client = new ScriptedChatClient(token => ToolBatch(token,
        new("first", "effect", null), new("second", "effect", null)));
    var session = new PrimarySession(store.Sessions.CreatePrimary(Guid.NewGuid(), Path.GetDirectoryName(database.Path)),
        store, _ => client, new ToolCatalog([tool]));
    UserMessageReceipt receipt = await session.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, "go", TestLlmSelection.Default));
    Guid execution = receipt.ExecutionId!.Value;
    Task<SessionExecutionResult> settlement = session.WaitForExecutionFinishAsync(execution);
    try {
      try {
        await firstEntered.Task.WaitAsync(TestTimeout);
        await failureReached.Task.WaitAsync(TestTimeout);
        Assert.False(settlement.IsCompleted);
        Assert.Equal(1, client.Calls);
      } finally {
        firstRelease.TrySetResult();
        // A timeout is not accepted as permission to close resources underneath owned work.
        Exception failure = await Assert.ThrowsAnyAsync<Exception>(() => settlement.WaitAsync(TestTimeout));
        Assert.IsNotType<TimeoutException>(failure);
      }
      SessionSnapshot snapshot = await session.ReadSnapshotAsync();
      Assert.True(snapshot.AdmissionFenced);
      Assert.Equal(execution, snapshot.UnsettledExecutionId);
      Assert.Null(snapshot.LastSettlement);
      Assert.NotNull(Assert.Single(StoredTools.Read(database), call => call.CallId == "first").ResultJson);
      Assert.Equal(1, client.Calls);
    } finally {
      if (settlement.IsCompleted) {
        store.Dispose();
        client.Dispose();
        database.Dispose();
      }
    }
  }

  [Fact]
  public async Task InterruptDuringResultPruningDoesNotReplaceSelectedSuccess() {
    using var images = new HeldImages();
    var tool = new TestAgentTool("effect", (_, _, _) =>
        Task.FromResult(new ToolOutput("ordinary success", images)));
    var client = new ScriptedChatClient(token => ToolBatch(token, new FunctionCallContent("call", "effect", null)));
    await using var fixture = new ExecutionFixture(client, tools: [tool]);
    Guid execution = await fixture.StartExecutionAsync("go");
    Task<SessionExecutionResult> draining = fixture.Session.WaitForExecutionFinishAsync(execution);
    bool interrupted = false;
    try {
      await images.Entered.Task.WaitAsync(TestTimeout);
      Assert.Equal(StopStatus.Requested, (await fixture.Session.RequestStopAsync(execution).WaitAsync(TestTimeout)).Status);
      interrupted = true;
    } finally {
      images.Release();
      if (interrupted)
        await WaitForPauseAsync(fixture.Session, execution, draining);
    }

    StoredTool saved = Assert.Single(StoredTools.Read(fixture.Database));
    Assert.Equal(ExecutionOutcome.Completed, saved.Outcome);
    Assert.Contains("ordinary success", saved.ResultJson!, StringComparison.Ordinal);
    Assert.Equal(1, client.Calls);
  }

  private sealed class HeldImages : IReadOnlyList<DataContent>, IDisposable {
    private readonly ManualResetEventSlim release = new();
    internal TaskCompletionSource Entered { get; } = Signal();
    public int Count {
      get {
        Entered.TrySetResult();
        if (!release.Wait(TestTimeout))
          throw new TimeoutException("The test did not release result pruning.");
        return 0;
      }
    }
    public DataContent this[int index] => throw new ArgumentOutOfRangeException(nameof(index));
    public IEnumerator<DataContent> GetEnumerator() => Enumerable.Empty<DataContent>().GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    internal void Release() => release.Set();
    public void Dispose() => release.Dispose();
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task InterruptedRunRecordsWhetherTheFileWasSaved(bool savedBeforeStop) {
    var write = new ClaudeWriteTool(new WriteTool(new FileMutationQueue()));
    var ready = Signal();
    var tool = new TestAgentTool("save", async (args, context, cancellation) => {
      var stopped = Signal();
      using var registration = cancellation.Register(() => stopped.TrySetResult());
      ToolOutput? saved = savedBeforeStop ? await write.RunAsync(args, context, cancellation) : null;
      ready.TrySetResult();
      await stopped.Task.WaitAsync(TestTimeout, CancellationToken.None);
      return saved ?? await write.RunAsync(args, context, cancellation);
    });
    var args = new Dictionary<string, object?> { ["file_path"] = "note.txt", ["content"] = "new" };
    var client = new ScriptedChatClient(token => ToolBatch(token, new FunctionCallContent("call", "save", args)));
    await using var fixture = new ExecutionFixture(client, tools: [tool]);
    string path = Path.Combine(Path.GetDirectoryName(fixture.Database.Path)!, "note.txt");
    await File.WriteAllTextAsync(path, "old");
    Guid execution = await fixture.StartExecutionAsync("go");
    await ready.Task.WaitAsync(TestTimeout);
    await fixture.Session.RequestStopAsync(execution);
    await WaitForPauseAsync(fixture.Session, execution);

    StoredTool result = Assert.Single(StoredTools.Read(fixture.Database));
    Assert.Equal(savedBeforeStop ? "new" : "old", await File.ReadAllTextAsync(path));
    Assert.Equal(savedBeforeStop ? ExecutionOutcome.Completed : ExecutionOutcome.Cancelled, result.Outcome);
    using var json = JsonDocument.Parse(result.ResultJson!);
    Assert.Equal(savedBeforeStop ? "Wrote 3 bytes." : "Interrupted. No file change was saved.",
        json.RootElement.GetProperty("text").GetString());
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task ReturnedOutputAfterInterruptDoesNotOverrideUncertainOutcome(bool isError) {
    var entered = Signal();
    var tool = new TestAgentTool("cancelled", async (_, _, cancellation) => {
      var stopped = Signal();
      using CancellationTokenRegistration registration = cancellation.Register(() => stopped.TrySetResult());
      entered.TrySetResult();
      await stopped.Task;
      return new ToolOutput("returned after cancellation", [], IsError: isError);
    });
    var client = new ScriptedChatClient(token => ToolBatch(token, new FunctionCallContent("cancel", "cancelled", null)));
    await using var fixture = new ExecutionFixture(client, tools: [tool]);
    Guid execution = await fixture.StartExecutionAsync("go");
    await entered.Task.WaitAsync(TestTimeout);
    await fixture.Session.RequestStopAsync(execution);
    await WaitForPauseAsync(fixture.Session, execution);
    StoredTool interrupted = Assert.Single(StoredTools.Read(fixture.Database));
    Assert.Equal(ExecutionOutcome.Failed, interrupted.Outcome);
    Assert.Equal("interrupted; may or may not have run", interrupted.Error);
    Assert.Equal(1, client.Calls);
  }

  [Fact]
  public async Task ReplyOrderAdmitsSamePathMutationsAndReadsWithSavedInvocationContext() {
    var files = new FileMutationQueue();
    var entered = Signal();
    var release = Signal();
    var readAdmitted = Signal();
    var effects = new List<string>();
    var admissions = new List<string>();
    int requests = 0;
    string? directory = null;
    Guid? requestId = null;
    var tool = new TestAgentTool("ordered", (_, context, cancellation) => {
      Assert.Equal(directory, context.WorkingDirectory);
      requestId ??= context.RequestId;
      Assert.Equal(requestId, context.RequestId);
      Assert.NotEqual(Guid.Empty, context.RequestId);
      Assert.False(context.ModelAcceptsImages);
      admissions.Add(context.CallId);
      string path = Path.Combine(context.WorkingDirectory, "same-file");
      if (context.CallId == "read") {
        Task<ToolOutput> result = files.ReadAfterMutationsAsync(path, token =>
            Task.FromResult(new ToolOutput(string.Join(",", effects), [])), cancellation);
        readAdmitted.TrySetResult();
        return result;
      }
      return files.RunMutationAsync(path, async token => {
        if (context.CallId == "first") {
          entered.TrySetResult();
          await release.Task.WaitAsync(token);
        }
        effects.Add(context.CallId);
        return new ToolOutput(context.CallId, []);
      }, cancellation);
    });
    var client = new ScriptedChatClient(token => Interlocked.Increment(ref requests) == 1
        ? ToolBatch(token, new("first", "ordered", null), new("second", "ordered", null), new("read", "ordered", null))
        : Complete(token));
    await using var fixture = new ExecutionFixture(client, tools: [tool]);
    directory = Path.GetDirectoryName(fixture.Database.Path)!;
    Guid execution = await fixture.StartExecutionAsync("go");
    Task<SessionExecutionResult> settlement = fixture.Session.WaitForExecutionFinishAsync(execution);
    try {
      await entered.Task.WaitAsync(TestTimeout);
      await readAdmitted.Task.WaitAsync(TestTimeout);
      Assert.Equal(new[] { "first", "second", "read" }, admissions);
      Assert.Empty(effects);
    } finally {
      release.TrySetResult();
      await settlement.WaitAsync(TestTimeout);
    }
    Assert.Equal(new[] { "first", "second" }, effects);
    FunctionResultContent read = Assert.Single(client.LastRequest.SelectMany(message => message.Contents)
        .OfType<FunctionResultContent>(), result => result.CallId == "read");
    Assert.Equal("first,second", Assert.IsType<string>(read.Result));
  }

  [Fact]
  public async Task ToolEffectsWaitForSuccessfulProviderCleanup() {
    int effects = 0;
    AIFunction effect = AIFunctionFactory.Create(() => Interlocked.Increment(ref effects), name: "effect");
    var cleanupEntered = Signal();
    var cleanupRelease = Signal();
    int requests = 0;
    var client = new ScriptedChatClient(token => Interlocked.Increment(ref requests) == 1
        ? new HeldDisposal(ToolCall(token), cleanupEntered, cleanupRelease.Task)
        : Complete(token));
    await using var fixture = new ExecutionFixture(client, tools: [effect]);
    Guid executionId = await fixture.StartExecutionAsync("go");
    Task<SessionExecutionResult> settlement = fixture.Session.WaitForExecutionFinishAsync(executionId);

    try {
      await cleanupEntered.Task.WaitAsync(TestTimeout);
      Assert.Equal(0, Volatile.Read(ref effects));
      Assert.False(settlement.IsCompleted);
    } finally {
      cleanupRelease.TrySetResult();
      await settlement.WaitAsync(TestTimeout);
    }

    Assert.Equal(ExecutionOutcome.Completed, (await settlement).Outcome);
    Assert.Equal(1, Volatile.Read(ref effects));
    Assert.Equal(2, client.Calls);
    Assert.Equal("call", Assert.Single(client.LastRequest.SelectMany(message => message.Contents)
        .OfType<FunctionResultContent>()).CallId);

    static async IAsyncEnumerable<ChatResponseUpdate> ToolCall(
        [EnumeratorCancellation] CancellationToken token) {
      await Task.CompletedTask;
      token.ThrowIfCancellationRequested();
      yield return new() {
        Contents = [new FunctionCallContent("call", "effect", null)],
        FinishReason = ChatFinishReason.ToolCalls
      };
    }
  }

  [Fact]
  public async Task InterleavedTextAndCallsPersistInProviderOrderWithGlobalRunCursors() {
    int requests = 0;
    AIFunction effect = AIFunctionFactory.Create(() => "result", name: "effect");
    var client = new ScriptedChatClient(token => Interlocked.Increment(ref requests) == 1
        ? Interleaved(token) : Complete(token));
    await using var fixture = new ExecutionFixture(client, tools: [effect]);
    Guid executionId = await fixture.StartExecutionAsync("go");

    await AssertExecutionOutcomeAsync(fixture.Session, executionId, ExecutionOutcome.Completed);
    StoredEntry[] entries = ReadEntries(fixture.Database);
    Assert.Equal(new[] { 0, 1, 2, 1, 1 }, entries.Select(entry => entry.Role));
    Assert.Equal(new[] { "before", "effect-call", "after" }, entries.Skip(1).Take(3).Select(entry => entry.Label));

    MessageRef before = new(executionId, entries[1].MessageId, MessageRole.Assistant, 0);
    MessageRef after = new(executionId, entries[3].MessageId, MessageRole.Assistant, 0);
    MessageContentPage first = await fixture.Session.Transcript.ReadContentAsync(new(before, 0, 0));
    MessageContentPage second = await fixture.Session.Transcript.ReadContentAsync(new(after, 0, 0));
    Assert.Equal("before", first.Text);
    Assert.Equal(new(before, 1, 0), first.AvailableThrough);
    Assert.True(first.IsClosed);
    Assert.Equal("after", second.Text);
    Assert.Equal(new(after, 2, 0), second.AvailableThrough);
    Assert.Equal(1, second.From.SegmentIndex);
    Assert.True(second.FinalOutputCommitted);

    Assert.All(entries, entry => {
      Assert.True(DateTimeOffset.TryParse(entry.CreatedAt, CultureInfo.InvariantCulture,
          DateTimeStyles.RoundtripKind, out DateTimeOffset created));
      Assert.Equal(TimeSpan.Zero, created.Offset);
    });
    Assert.True(Assert.Single(StoredTools.Read(fixture.Database)).Started);
    using (SqliteConnection connection = fixture.Database.OpenReadOnlyConnection())
    using (SqliteCommand command = connection.CreateCommand()) {
      command.CommandText = "SELECT started_at, ended_at FROM execution_tools;";
      using SqliteDataReader reader = await command.ExecuteReaderAsync();
      Assert.True(await reader.ReadAsync());
      Assert.True(DateTimeOffset.TryParse(reader.GetString(0), CultureInfo.InvariantCulture,
          DateTimeStyles.RoundtripKind, out DateTimeOffset startedAt));
      Assert.True(DateTimeOffset.TryParse(reader.GetString(1), CultureInfo.InvariantCulture,
          DateTimeStyles.RoundtripKind, out DateTimeOffset endedAt));
      Assert.Equal(TimeSpan.Zero, startedAt.Offset);
      Assert.Equal(TimeSpan.Zero, endedAt.Offset);
    }

    static async IAsyncEnumerable<ChatResponseUpdate> Interleaved([EnumeratorCancellation] CancellationToken token) {
      await Task.CompletedTask;
      token.ThrowIfCancellationRequested();
      yield return Text("before");
      yield return new() { Contents = [new FunctionCallContent("effect-call", "effect", new Dictionary<string, object?>())] };
      yield return Text("after");
      yield return new() { FinishReason = ChatFinishReason.ToolCalls };
    }
  }

  [Fact]
  public async Task CompletionOnlyCallsAreAppendedAfterText() {
    int requests = 0;
    AIFunction effect = AIFunctionFactory.Create(() => "result", name: "effect");
    var client = new ScriptedChatClient(token => Interlocked.Increment(ref requests) == 1
        ? TextThenCall(token) : Complete(token));
    await using var fixture = new ExecutionFixture(client, tools: [effect]);
    Guid executionId = await fixture.StartExecutionAsync("go");

    await AssertExecutionOutcomeAsync(fixture.Session, executionId, ExecutionOutcome.Completed);
    Assert.Equal(new[] { 0, 1, 2, 1 }, ReadEntries(fixture.Database).Select(entry => entry.Role));
    Assert.Equal(new[] { "visible", "effect-call" }, ReadEntries(fixture.Database).Skip(1).Take(2).Select(entry => entry.Label));

    static async IAsyncEnumerable<ChatResponseUpdate> TextThenCall([EnumeratorCancellation] CancellationToken token) {
      await Task.CompletedTask;
      token.ThrowIfCancellationRequested();
      yield return Text("visible");
      yield return new() {
        Contents = [new FunctionCallContent("effect-call", "effect", new Dictionary<string, object?>())],
        FinishReason = ChatFinishReason.ToolCalls
      };
    }
  }

  [Fact]
  public async Task FailedObservedCallIsNeverAuthorizedOrStarted() {
    int effects = 0;
    AIFunction effect = AIFunctionFactory.Create(() => ++effects, name: "effect");
    var client = new ScriptedChatClient(FailAfterCall);
    await using var fixture = new ExecutionFixture(client, tools: [effect]);
    Guid executionId = await fixture.StartExecutionAsync("go");

    await AssertExecutionOutcomeAsync(fixture.Session, executionId, ExecutionOutcome.Failed);
    Assert.Equal(0, effects);
    Assert.Empty(StoredTools.Read(fixture.Database));
    StoredEntry reserved = Assert.Single(ReadEntries(fixture.Database), entry => entry.Role == 2);
    Assert.Equal("effect-call", reserved.Label);
    Assert.NotNull(reserved.CreatedAt);
    StoredRequest owner = Assert.Single(StoredExecutions.ReadRequests(fixture.Database),
        request => request.RequestId == reserved.RequestId);
    Assert.Equal(ExecutionOutcome.Failed, owner.Outcome);

    static async IAsyncEnumerable<ChatResponseUpdate> FailAfterCall([EnumeratorCancellation] CancellationToken token) {
      await Task.CompletedTask;
      token.ThrowIfCancellationRequested();
      yield return Text("working");
      yield return new() { Contents = [new FunctionCallContent("effect-call", "effect", new Dictionary<string, object?>())] };
      yield return new() { FinishReason = ChatFinishReason.Length };
    }
  }

  [Fact]
  public async Task PayloadsLargerThanSixteenKiBPersistReconstructAndReadInBoundedPages() {
    string userText = new('u', 20_000);
    string assistantText = new('a', 35_000);
    string largeArgument = new('x', 20_000);
    string largeResult = new('r', 21_000);
    int requests = 0;
    AIFunction large = AIFunctionFactory.Create((string payload) => largeResult, name: "large");
    var client = new ScriptedChatClient(token => Interlocked.Increment(ref requests) == 1
        ? LargeToolRequest(token, assistantText, largeArgument) : Complete(token));
    await using var fixture = new ExecutionFixture(client, tools: [large]);
    Guid executionId = await fixture.StartExecutionAsync(userText);

    await AssertExecutionOutcomeAsync(fixture.Session, executionId, ExecutionOutcome.Completed);
    Assert.Equal(userText, Assert.Single(client.Requests[0], message => message.Role == ChatRole.User).Text);
    ChatMessage[] continuation = client.Requests[1].ToArray();
    Assert.Equal(assistantText, Assert.Single(continuation.Where(message => message.Role == ChatRole.Assistant)
        .SelectMany(message => message.Contents).OfType<TextContent>()).Text);
    FunctionCallContent savedCall = Assert.Single(continuation.SelectMany(message => message.Contents).OfType<FunctionCallContent>());
    Assert.Equal(largeArgument, Assert.IsType<JsonElement>(savedCall.Arguments!["payload"]).GetString());
    FunctionResultContent savedResult = Assert.Single(continuation.SelectMany(message => message.Contents).OfType<FunctionResultContent>());
    Assert.Equal(largeResult, Assert.IsType<string>(savedResult.Result));

    StoredTool tool = Assert.Single(StoredTools.Read(fixture.Database));
    Assert.True(System.Text.Encoding.UTF8.GetByteCount(tool.ArgumentsJson) > 16 * 1024);
    Assert.True(System.Text.Encoding.UTF8.GetByteCount(tool.ResultJson!) > 16 * 1024);

    Guid submissionId = Assert.Single(StoredExecutions.Read(fixture.Database)).SubmissionId;
    var userRef = new MessageRef(executionId, submissionId, MessageRole.User, 0);
    MessageContentPage userPage = await fixture.Session.Transcript.ReadContentAsync(new(userRef, 0, 0));
    Assert.Equal(16 * 1024, Encoding.UTF8.GetByteCount(userPage.Text));
    Assert.True(userPage.HasMore);
    MessageContentPage userRemainder = await fixture.Session.Transcript.ReadContentAsync(userPage.Next);
    Assert.Equal(userText, userPage.Text + userRemainder.Text);

    StoredEntry assistant = ReadEntries(fixture.Database).First(entry => entry.Role == 1);
    var assistantRef = new MessageRef(executionId, assistant.MessageId, MessageRole.Assistant, 0);
    MessageContentPage page = await fixture.Session.Transcript.ReadContentAsync(new(assistantRef, 0, 0));
    Assert.True(page.HasMore);
    Assert.InRange(Encoding.UTF8.GetByteCount(page.Text), 1, 16 * 1024);
    var savedAssistant = new StringBuilder(page.Text);
    MessageContentPage tail = page;
    while (tail.HasMore) {
      tail = await fixture.Session.Transcript.ReadContentAsync(tail.Next);
      savedAssistant.Append(tail.Text);
    }
    Assert.Equal(assistantText, savedAssistant.ToString());

    static async IAsyncEnumerable<ChatResponseUpdate> LargeToolRequest(
        [EnumeratorCancellation] CancellationToken token, string text, string argument) {
      await Task.CompletedTask;
      token.ThrowIfCancellationRequested();
      yield return Text(text);
      yield return new() {
        Contents = [new FunctionCallContent("large-call", "large", new Dictionary<string, object?> { ["payload"] = argument })]
      };
      yield return new() { FinishReason = ChatFinishReason.ToolCalls };
    }
  }

  private static StoredEntry[] ReadEntries(TemporaryDatabase database) {
    using SqliteConnection connection = database.OpenReadOnlyConnection();
    using SqliteCommand command = connection.CreateCommand();
    command.CommandText = """
      SELECT m.role, m.message_id, m.request_id, m.created_at,
          CASE WHEN m.role = 1 THEN CAST((SELECT text_utf8 FROM execution_output
              WHERE request_id = m.request_id AND chunk_index = m.first_chunk_index) AS TEXT) ELSE m.call_id END
      FROM execution_messages m ORDER BY m.ordinal;
      """;
    using SqliteDataReader reader = command.ExecuteReader();
    var entries = new List<StoredEntry>();
    while (reader.Read())
      entries.Add(new(reader.GetInt32(0), Guid.Parse(reader.GetString(1)),
          reader.IsDBNull(2) ? null : Guid.Parse(reader.GetString(2)),
          reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(3) ? null : reader.GetString(3)));
    return entries.ToArray();
  }

  private sealed record StoredEntry(int Role, Guid MessageId, Guid? RequestId, string? Label, string? CreatedAt);

  [Fact]
  public void AToolSettledWithoutStartingHasNoExecutionTimes() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    Guid execution = Guid.NewGuid();
    var identity = new ExecutionIdentity(session, execution, 0);
    store.UserMessages.Submit(session, 0,
        new(Guid.NewGuid(), 0, "request", TestLlmSelection.Default), true, execution);
    Guid request = store.SessionExecutions.CreateNextRequest(identity)!.RequestId;
    Assert.True(store.SessionExecutions.StartRequest(identity, request));
    var call = new LlmToolCall("never-started", "fake", JsonSerializer.SerializeToElement(new { }));
    Assert.True(store.LlmResponses.Append(identity, new(request, Guid.NewGuid(), 0, "", true)));
    Assert.True(store.LlmResponses.CompleteRequest(identity,
        new(request, ExecutionOutcome.Completed, ToolCalls: [call])));

    Assert.Equal(ExecutionOutcome.Cancelled,
        store.SessionExecutions.TryFinish(session, execution, ExecutionOutcome.Cancelled)!.Outcome);
    Assert.False(Assert.Single(StoredTools.Read(database)).Started);
    using SqliteConnection connection = database.OpenReadOnlyConnection();
    using SqliteCommand command = connection.CreateCommand();
    command.CommandText = "SELECT started_at, ended_at FROM execution_tools;";
    using SqliteDataReader reader = command.ExecuteReader();
    Assert.True(reader.Read());
    Assert.True(reader.IsDBNull(0));
    Assert.True(reader.IsDBNull(1));
  }

  [Theory]
  [InlineData(1, "without a supported finish reason")]
  [InlineData(2, "duplicate tool call ID")]
  [InlineData(128, null)]
  [InlineData(129, "at most 128 tool calls")]
  public async Task ToolBatchRunsOnlyAfterFullValidation(int count, string? rejection) {
    int effects = 0;
    AIFunction effect = AIFunctionFactory.Create(() => Interlocked.Increment(ref effects), name: "effect");
    int requests = 0;
    var client = new ScriptedChatClient(token => ++requests == 1 ? Batch(token) : Complete(token));
    await using var fixture = new ExecutionFixture(client, tools: [effect]);
    Guid executionId = await fixture.StartExecutionAsync("go");

    if (rejection is null) {
      await AssertExecutionOutcomeAsync(fixture.Session, executionId, ExecutionOutcome.Completed);
      Assert.Equal(count, effects);
      var results = client.LastRequest.SelectMany(message => message.Contents).OfType<FunctionResultContent>();
      Assert.Equal(Enumerable.Range(0, count).Select(i => $"call-{i}"), results.Select(result => result.CallId));
      return;
    }

    await AssertExecutionOutcomeAsync(fixture.Session, executionId, ExecutionOutcome.Failed);
    Assert.Equal(0, effects);
    Assert.Equal(1, client.Calls);
    Assert.Empty(StoredTools.Read(fixture.Database));
    Assert.Contains(rejection, Assert.Single(StoredExecutions.ReadRequests(fixture.Database)).Error, StringComparison.Ordinal);

    async IAsyncEnumerable<ChatResponseUpdate> Batch([EnumeratorCancellation] CancellationToken token) {
      await Task.CompletedTask;
      for (int i = 0; i < count; i++) {
        token.ThrowIfCancellationRequested();
        string id = count == 2 ? "duplicate" : $"call-{i}";
        yield return new() { Contents = [new FunctionCallContent(id, "effect", null)] };
      }
      if (count > 1)
        yield return new() { FinishReason = ChatFinishReason.ToolCalls };
    }
  }
}
