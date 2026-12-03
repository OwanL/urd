using Urd.Core.Execution;
using Urd.Core.Sessions;
using Xunit;

namespace Urd.Backend.Tests.Sessions;

public sealed class TranscriptDraftTests {
  [Fact]
  public void PromotedDraftStaysInSyncUntilSettlementWhileDiscardedDraftDisappears() {
    var notifications = new SessionNotifications(Guid.NewGuid());
    using var buffer = new ToolDraftBuffer(Guid.NewGuid(), Guid.NewGuid(), notifications.ToolDraftGate,
        notifications.PublishToolDraft);
    buffer.Complete(0, "placed", "read", "{\"path\":\"README.md\"}"u8);
    buffer.Append(1, "discarded", "write", "{}"u8);
    ToolDraftUpdate drafted = notifications.ReadTranscriptSync().Drafts[0];
    Assert.Equal("drafted", drafted.State);

    buffer.Promote(drafted.EntryId);
    buffer.Retire();

    ToolDraftUpdate promoted = Assert.Single(notifications.ReadTranscriptSync().Drafts);
    Assert.Equal("promoted", promoted.State);
    Assert.Equal(drafted.EntryId, promoted.EntryId);
    Assert.Equal(drafted.Head, promoted.Head);

    notifications.ClearToolDrafts();
    Assert.Empty(notifications.ReadTranscriptSync().Drafts);
  }
}
