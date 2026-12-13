using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.Usage;
using Urd.Server;
using Xunit;
using static Urd.Backend.Tests.Hosting.TranscriptWatchFixture;

namespace Urd.Backend.Tests.Hosting;

public sealed class TranscriptChildWatchTests {
  [Fact]
  public async Task ActiveChildWatchPublishesSnapshotAndReconciledUpdates() {
    await using var host = new TranscriptWatchFixture();
    Guid root = (await host.Sessions.CreatePrimaryAsync()).Id;
    var childRecord = host.Store.Sessions.CreateSubagent(Guid.NewGuid(), root, "child");
    Guid child = childRecord.Id;
    await host.Sessions.Registry.RunOpenAsync(() => {
      host.Sessions.Registry.TrackChild(new SubagentSession(childRecord, host.Store, _ => throw new InvalidOperationException("No provider request.")),
          parentExecutionId: Guid.Empty);
      return true;
    });
    Assert.True(await host.Sessions.IsSubagentLiveAsync(child));
    var run = TranscriptWorkFixture.Begin(host.Store, child);
    Guid provider = TranscriptWorkFixture.StartRequest(host.Store, run), message = Guid.NewGuid();
    Assert.True(host.Store.LlmResponses.Append(run, new(provider, message, 0, "child initial", false)));
    await host.Page.UpdateAsync(host.Sessions, [root], [root], host.Deadline.Token);
    var watch = new TranscriptWatchRequest(TranscriptWatchRequest.CurrentVersion, child, Guid.NewGuid(),
        TranscriptWatchTarget.Tail, Command: 1, Root: root);
    Assert.Equal(204, await host.Page.SetTranscriptAsync(watch, host.Deadline.Token));
    var snapshot = await ReadFrameAsync(host.Page, "transcriptSnapshot", watch.RequestId, host.Deadline.Token);
    Assert.Contains("child initial", snapshot.GetRawText(), StringComparison.Ordinal);

    Assert.True(host.Store.LlmResponses.Append(run, new(provider, message, 1, " child update", true)));
    host.Publisher.Reconcile();
    var delta = await ReadFrameAsync(host.Page, "transcriptDelta", watch.RequestId, host.Deadline.Token);
    Assert.Contains("child update", delta.GetRawText(), StringComparison.Ordinal);
    Assert.Equal(snapshot.GetProperty("epoch").GetGuid(), delta.GetProperty("epoch").GetGuid());
    Assert.Equal(snapshot.GetProperty("sequence").GetInt64(), delta.GetProperty("baseSequence").GetInt64());
  }

  [Fact]
  public async Task ParentCardPublishesChildCreationAndNestedUsageWithoutHeartbeat() {
    await using var host = new TranscriptWatchFixture();
    Guid root = (await host.Sessions.CreatePrimaryAsync()).Id;
    var run = TranscriptWorkFixture.Begin(host.Store, root);
    Guid request = TranscriptWorkFixture.StartRequest(host.Store, run);
    Assert.True(host.Store.LlmResponses.RecordToolCall(run, request, "delegate", "subagent"));
    await host.Page.UpdateAsync(host.Sessions, [root], [root], host.Deadline.Token);
    var watch = new TranscriptWatchRequest(TranscriptWatchRequest.CurrentVersion, root, Guid.NewGuid(),
        TranscriptWatchTarget.Tail, Command: 1);
    Assert.Equal(204, await host.Page.SetTranscriptAsync(watch, host.Deadline.Token));
    var snapshot = await ReadFrameAsync(host.Page, "transcriptSnapshot", watch.RequestId, host.Deadline.Token);
    Assert.Null(ChildCard(snapshot));

    Guid child = host.Store.Sessions.CreateSubagent(Guid.NewGuid(), root, "delegate", owningRequestId: request).Id;
    var created = await ReadCardAsync();
    Assert.Equal(child, created.GetProperty("sessionId").GetGuid());
    Assert.False(created.TryGetProperty("costUsd", out var unknown) && unknown.ValueKind == JsonValueKind.Number);

    Guid grandchild = host.Store.Sessions.CreateSubagent(Guid.NewGuid(), child, "nested").Id;
    host.Store.Usage.Begin(new UsageRequest(Guid.NewGuid(), grandchild, "provider", "model", "conversation", DateTimeOffset.UtcNow,
        null, 1.23m, true, null, null, null, TestLlmSelection.Default.Connection.Id));
    var charged = await ReadCardAsync();
    Assert.Equal(child, charged.GetProperty("sessionId").GetGuid());
    Assert.Equal(1.23m, charged.GetProperty("costUsd").GetDecimal());

    async Task<JsonElement> ReadCardAsync() {
      while (true) {
        var delta = await ReadFrameAsync(host.Page, "transcriptDelta", watch.RequestId, host.Deadline.Token);
        if (ChildCard(delta) is { } card)
          return card;
      }
    }

    static JsonElement? ChildCard(JsonElement frame) => frame.TryGetProperty("window", out var window)
        && window.ValueKind == JsonValueKind.Object
        ? window.GetProperty("rows").EnumerateArray().Where(row => row.TryGetProperty("child", out var child)
            && child.ValueKind == JsonValueKind.Object).Select(row => (JsonElement?)row.GetProperty("child")).SingleOrDefault()
        : null;
  }

  [Fact]
  public async Task RetainedNestedChildRequiresRegisteredMatchingPrimaryRoot() {
    await using var host = new TranscriptWatchFixture();
    Guid root = (await host.Sessions.CreatePrimaryAsync()).Id;
    Guid other = (await host.Sessions.CreatePrimaryAsync()).Id;
    Guid child = host.Store.Sessions.CreateSubagent(Guid.NewGuid(), root, "child").Id;
    Guid nested = host.Store.Sessions.CreateSubagent(Guid.NewGuid(), child, "nested").Id;
    TranscriptWorkFixture.Append(host.Store, nested, 0).Settle(host.Store);
    var watch = new TranscriptWatchRequest(TranscriptWatchRequest.CurrentVersion, nested, Guid.NewGuid(),
        TranscriptWatchTarget.Tail, Command: 1, Root: root);

    Assert.Equal(403, await host.Page.SetTranscriptAsync(watch, host.Deadline.Token));
    await host.Page.UpdateAsync(host.Sessions, [root, other], [root], host.Deadline.Token);
    Assert.Equal(403, await host.Page.SetTranscriptAsync(watch with { Command = 2, RequestId = Guid.NewGuid(), Root = other }, host.Deadline.Token));
    Assert.Equal(403, await host.Page.SetTranscriptAsync(watch with { Command = 3, RequestId = Guid.NewGuid(), Root = child }, host.Deadline.Token));
    Assert.Equal(403, await host.Page.SetTranscriptAsync(watch with { Command = 4, RequestId = Guid.NewGuid(), Root = null }, host.Deadline.Token));
    watch = watch with { Command = 5, RequestId = Guid.NewGuid() };
    Assert.Equal(204, await host.Page.SetTranscriptAsync(watch, host.Deadline.Token));
    var snapshot = await ReadFrameAsync(host.Page, "transcriptSnapshot", watch.RequestId, host.Deadline.Token);
    Assert.Contains("answer", snapshot.GetRawText(), StringComparison.Ordinal);
    Assert.NotEmpty(snapshot.GetProperty("window").GetProperty("rows").EnumerateArray());
  }

  [Theory]
  [InlineData(false, false)]
  [InlineData(true, false)]
  [InlineData(true, true)]
  public async Task RetainedDescendantBoardIsInvalidatedWithoutWaitingForReconciliation(bool closeRoot, bool emptyBoard) {
    await using var host = new TranscriptWatchFixture();
    Guid root = (await host.Sessions.CreatePrimaryAsync()).Id;
    Guid destination = (await host.Sessions.CreatePrimaryAsync()).Id;
    Guid parent = host.Store.Sessions.CreateSubagent(Guid.NewGuid(), root, "child").Id;
    Guid child = host.Store.Sessions.CreateSubagent(Guid.NewGuid(), parent, "grandchild").Id;
    var run = TranscriptWorkFixture.Begin(host.Store, child);
    Guid provider = TranscriptWorkFixture.StartRequest(host.Store, run);
    Assert.True(host.Store.LlmResponses.Append(run, new(provider, Guid.NewGuid(), 0, "child content", IsFinal: closeRoot)));
    if (closeRoot) {
      Assert.True(host.Store.LlmResponses.CompleteRequest(run, new(provider, ExecutionOutcome.Completed)));
      Assert.NotNull(host.Store.SessionExecutions.TryFinish(child, run.ExecutionId, ExecutionOutcome.Completed, canStartQueuedInput: false).Result);
    }
    await host.Page.UpdateAsync(host.Sessions, [root, destination], [root], host.Deadline.Token);
    var watch = new TranscriptWatchRequest(TranscriptWatchRequest.CurrentVersion, child, Guid.NewGuid(),
        TranscriptWatchTarget.Tail, Command: 1, Root: root);
    Assert.Equal(204, await host.Page.SetTranscriptAsync(watch, host.Deadline.Token));
    var snapshot = await ReadFrameAsync(host.Page, "transcriptSnapshot", watch.RequestId, host.Deadline.Token);
    long[] ordinals = snapshot.GetProperty("window").GetProperty("rows").EnumerateArray()
        .Select(row => row.GetProperty("entryOrder").GetInt64()).ToArray();
    Assert.NotEmpty(ordinals);
    var next = new TranscriptWatchRequest(TranscriptWatchRequest.CurrentVersion, destination, Guid.NewGuid(),
        TranscriptWatchTarget.Tail, Command: 2,
        RetainedBoards: [new(child, snapshot.GetProperty("historyRevision").GetInt64(), emptyBoard ? [] : ordinals, Root: root)]);
    Assert.Equal(204, await host.Page.SetTranscriptAsync(next, host.Deadline.Token));
    await ReadFrameAsync(host.Page, "transcriptSnapshot", next.RequestId, host.Deadline.Token);
    if (closeRoot)
      Assert.True(host.Store.DeletePrimarySession(root));
    else
      Assert.Equal((true, true), host.Store.LlmResponses.DiscardProvisionalResponse(run, provider));
    var invalidation = await ReadFrameAsync(host.Page, "transcriptInvalidate", next.RequestId, host.Deadline.Token);
    Assert.Equal(child, Assert.Single(invalidation.GetProperty("invalidatedSessions").EnumerateArray()).GetGuid());
  }

}
