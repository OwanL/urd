using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.Tools;
using Xunit;
using static Urd.Backend.Tests.Support.ScriptedResponses;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Sessions;

public sealed class SessionActivityTests {
  [Fact]
  public async Task LivePhasesFollowObservedUpdatesAndVanishAfterInterruptDrains() {
    var waiting = Signal();
    var sendReasoning = Signal();
    var reasoning = Signal();
    var sendText = Signal();
    var generating = Signal();
    var draining = Signal();
    var finishDrain = Signal();
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    using var client = new ScriptedChatClient(StreamAsync);
    await using var manager = new SessionManager(store, _ => client, [], Path.GetDirectoryName(database.Path)!);
    PrimarySession session = await manager.CreatePrimaryAsync();
    Guid run = await StartAsync(session);
    try {
      await waiting.Task.WaitAsync(TestTimeout);
      ActivityNode initial = await ReadAsync();
      Assert.Equal("Waiting for model", initial.Phase?.Label);
      Assert.Empty(initial.Calls);
      Assert.Null(await manager.ReadActivityAsync(session.Id, Guid.NewGuid()));
      Assert.Null(await manager.ReadActivityAsync(Guid.NewGuid(), run));

      sendReasoning.TrySetResult();
      await reasoning.Task.WaitAsync(TestTimeout);
      Assert.Equal("Reasoning", (await ReadAsync()).Phase?.Label);
      sendText.TrySetResult();
      await generating.Task.WaitAsync(TestTimeout);
      Assert.Equal("Generating", (await ReadAsync()).Phase?.Label);
      Assert.Equal("Waiting for model", initial.Phase?.Label);

      Task<SessionExecutionResult> settlement = session.WaitForExecutionFinishAsync(run);
      Assert.Equal(StopStatus.Requested, (await session.RequestStopAsync(run, StopAction.Interrupt)).Status);
      await draining.Task.WaitAsync(TestTimeout);
      Assert.Equal("Stopping", (await ReadAsync()).Phase?.Label);
      finishDrain.TrySetResult();
      await WaitForPauseAsync(session, run, settlement);
      Assert.Null(await manager.ReadActivityAsync(session.Id, run));
    } finally {
      finishDrain.TrySetResult();
    }

    async Task<ActivityNode> ReadAsync() => Assert.IsType<ActivityNode>(await manager.ReadActivityAsync(session.Id, run));

    async IAsyncEnumerable<ChatResponseUpdate> StreamAsync([EnumeratorCancellation] CancellationToken token) {
      yield return new() { Contents = [new UsageContent()] };
      waiting.TrySetResult();
      await sendReasoning.Task.WaitAsync(token);
      yield return new() { Contents = [new TextReasoningContent("observed thought")] };
      reasoning.TrySetResult();
      await sendText.Task.WaitAsync(token);
      yield return Text("observed text");
      generating.TrySetResult();
      try {
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
      } finally {
        draining.TrySetResult();
        await finishDrain.Task;
      }
    }
  }

  [Fact]
  public async Task ActivityBoundsLargeBatchesAndDoesNotRewriteCancellationIdentities() {
    const int batches = 5;
    const int callsPerBatch = 16;
    string oversizedCallId = new('x', 1025);
    var finish = Signal();
    var waiting = Signal();
    int request = 0;
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    using var client = new ScriptedChatClient(Response);
    var tool = new TestAgentTool("hold", async (_, _, cancellation) => {
      await finish.Task.WaitAsync(cancellation);
      return new ToolOutput("completed", []);
    });
    await using var manager = new SessionManager(store, _ => client, [tool], Path.GetDirectoryName(database.Path)!);
    PrimarySession session = await manager.CreatePrimaryAsync();
    Guid run = await StartAsync(session);
    try {
      await waiting.Task.WaitAsync(TestTimeout);
      ActivityNode activity = Assert.IsType<ActivityNode>(await manager.ReadActivityAsync(session.Id, run));
      Assert.Equal("Waiting for model", activity.Phase?.Label);
      Assert.InRange(activity.Calls.Count, 62, 63);
      Assert.Equal(batches * callsPerBatch, activity.Calls.Count + Assert.IsType<int>(activity.AdditionalCount));
      Assert.All(activity.Calls, call => {
        Assert.True(call.IsBackground);
        Assert.Null(call.Agent);
        Assert.NotEqual(oversizedCallId, call.CallId);
      });
      ActivityCall first = activity.Calls[0];
      Assert.False(await manager.RequestCancelActivityCallAsync(session.Id, Guid.NewGuid(), session.Id, run,
          first.RequestId, first.CallId));
      Assert.False(await manager.RequestCancelActivityCallAsync(session.Id, run, session.Id, run,
          Guid.NewGuid(), first.CallId));
    } finally {
      finish.TrySetResult();
    }
    Assert.Equal(ExecutionOutcome.Completed,
        (await session.WaitForExecutionFinishAsync(run).WaitAsync(TestTimeout)).Outcome);
    Assert.Null(await manager.ReadActivityAsync(session.Id, run));

    IAsyncEnumerable<ChatResponseUpdate> Response(CancellationToken token) {
      int batch = Interlocked.Increment(ref request);
      return batch <= batches ? ToolBatch(token, Enumerable.Range(0, callsPerBatch)
          .Select(index => new FunctionCallContent(batch == 1 && index == 0 ? oversizedCallId : $"call-{batch}-{index}",
              "hold", new Dictionary<string, object?> { ["background"] = true })).ToArray()) : CompleteAsync(token);
    }

    async IAsyncEnumerable<ChatResponseUpdate> CompleteAsync([EnumeratorCancellation] CancellationToken token) {
      waiting.TrySetResult();
      await finish.Task.WaitAsync(token);
      yield return new() { FinishReason = ChatFinishReason.Stop };
    }
  }

  private static async Task<Guid> StartAsync(PrimarySession session) => Assert.IsType<Guid>(
      (await session.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, "start", TestLlmSelection.Default))).ExecutionId);
}
