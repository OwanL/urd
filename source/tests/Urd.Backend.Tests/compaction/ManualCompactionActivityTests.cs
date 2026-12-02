using Microsoft.Extensions.AI;
using Urd.Backend.Tests.Support;
using Urd.Core.Compaction;
using Urd.Core.Execution;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Xunit;
using static Urd.Backend.Tests.Support.ScriptedResponses;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Compaction;

public sealed class ManualCompactionActivityTests {
  [Fact]
  public async Task ManualSummaryIsReportedAsLiveCompactionUntilItSettles() {
    var summaryEntered = Signal();
    var releaseSummary = Signal();
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    using var client = new ScriptedChatClient(Complete, async cancellation => {
      summaryEntered.TrySetResult();
      await releaseSummary.Task.WaitAsync(cancellation);
      return new ChatResponse(new ChatMessage(ChatRole.Assistant, "Retained summary")) {
        FinishReason = ChatFinishReason.Stop
      };
    });
    await using var manager = new SessionManager(store, _ => client, [], Path.GetDirectoryName(database.Path)!);
    PrimarySession session = await manager.CreatePrimaryAsync();
    await SubmitTurnAsync(session, "older: " + new string('x', 100_000));
    await SubmitTurnAsync(session, "latest turn");
    long revision = (await session.ReadSnapshotAsync()).HistoryRevision;
    CompactionReceipt receipt = Assert.IsType<CompactionReceipt>(await session.CompactAsync(
        new ManualCompactionRequest(Guid.NewGuid(), revision, TestLlmSelection.Default with { ContextWindow = 8_192 })));
    try {
      await summaryEntered.Task.WaitAsync(TestTimeout);
      ActivityNode activity = Assert.IsType<ActivityNode>(await manager.ReadActivityAsync(session.Id, receipt.ExecutionId));
      Assert.Equal(session.Id, activity.SessionId);
      Assert.Equal(receipt.ExecutionId, activity.ExecutionId);
      Assert.Equal("Compacting history", activity.Phase?.Label);
      Assert.Empty(activity.Calls);
      Assert.Null(await manager.ReadActivityAsync(session.Id, Guid.NewGuid()));
    } finally {
      releaseSummary.TrySetResult();
    }

    Assert.Equal(ExecutionOutcome.Completed,
        (await session.WaitForExecutionFinishAsync(receipt.ExecutionId).WaitAsync(TestTimeout)).Outcome);
    Assert.Null(await manager.ReadActivityAsync(session.Id, receipt.ExecutionId));
    Assert.NotNull(store.Compactions.ReadContext(session.Id, revision).PreviousCompaction);
  }

  private static async Task SubmitTurnAsync(PrimarySession session, string text) {
    UserMessageReceipt receipt = await session.SubmitUserMessageAsync(new(Guid.NewGuid(), 0, text, TestLlmSelection.Default));
    Assert.Equal(ExecutionOutcome.Completed,
        (await session.WaitForExecutionFinishAsync(Assert.IsType<Guid>(receipt.ExecutionId)).WaitAsync(TestTimeout)).Outcome);
  }
}
