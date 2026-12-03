using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class TranscriptChildWatchTests {
  [Fact]
  public async Task ActiveChildWatchPublishesSnapshotAndReconciledUpdates() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    await using var sessions = new SessionManager(store, _ => throw new InvalidOperationException("No provider request."));
    await using var publisher = new TranscriptSyncPublisher(store, sessions, (_, error) => throw error, TimeSpan.FromHours(1));
    using var page = new SessionEventPage(sessions.BootId, _ => { }, transcriptPublisher: publisher);
    using var deadline = new CancellationTokenSource(TestAsync.TestTimeout);
    Guid root = (await sessions.CreatePrimaryAsync()).Id;
    var childRecord = store.Sessions.CreateSubagent(Guid.NewGuid(), root, "child");
    Guid child = childRecord.Id;
    await sessions.Registry.RunOpenAsync(() => {
      sessions.Registry.TrackChild(new SubagentSession(childRecord, store, _ => throw new InvalidOperationException("No provider request.")),
          parentExecutionId: Guid.Empty);
      return true;
    });
    Assert.True(await sessions.IsSubagentLiveAsync(child));
    var run = TranscriptWorkFixture.Begin(store, child);
    Guid provider = TranscriptWorkFixture.StartRequest(store, run), message = Guid.NewGuid();
    Assert.True(store.LlmResponses.Append(run, new(provider, message, 0, "child initial", false)));
    await page.UpdateAsync(sessions, [root], [root], deadline.Token);
    var watch = new TranscriptWatchRequest(TranscriptWatchRequest.CurrentVersion, child, Guid.NewGuid(),
        TranscriptWatchTarget.Tail, Command: 1, Root: root);
    Assert.Equal(204, await page.SetTranscriptAsync(watch, deadline.Token));
    var snapshot = await ReadFrameAsync(page, "transcriptSnapshot", watch.RequestId, deadline.Token);
    Assert.Contains("child initial", snapshot.GetRawText(), StringComparison.Ordinal);

    Assert.True(store.LlmResponses.Append(run, new(provider, message, 1, " child update", true)));
    publisher.Reconcile();
    var delta = await ReadFrameAsync(page, "transcriptDelta", watch.RequestId, deadline.Token);
    Assert.Contains("child update", delta.GetRawText(), StringComparison.Ordinal);
    Assert.Equal(snapshot.GetProperty("epoch").GetGuid(), delta.GetProperty("epoch").GetGuid());
    Assert.Equal(snapshot.GetProperty("sequence").GetInt64(), delta.GetProperty("baseSequence").GetInt64());
  }

  [Fact]
  public async Task RetainedNestedChildRequiresRegisteredMatchingPrimaryRoot() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    await using var sessions = new SessionManager(store, _ => throw new InvalidOperationException("No provider request."));
    await using var publisher = new TranscriptSyncPublisher(store, sessions, (_, error) => throw error, TimeSpan.FromHours(1));
    using var page = new SessionEventPage(sessions.BootId, _ => { }, transcriptPublisher: publisher);
    using var deadline = new CancellationTokenSource(TestAsync.TestTimeout);
    Guid root = (await sessions.CreatePrimaryAsync()).Id;
    Guid other = (await sessions.CreatePrimaryAsync()).Id;
    Guid child = store.Sessions.CreateSubagent(Guid.NewGuid(), root, "child").Id;
    Guid nested = store.Sessions.CreateSubagent(Guid.NewGuid(), child, "nested").Id;
    TranscriptWorkFixture.Append(store, nested, 0).Settle(store);
    var watch = new TranscriptWatchRequest(TranscriptWatchRequest.CurrentVersion, nested, Guid.NewGuid(),
        TranscriptWatchTarget.Tail, Command: 1, Root: root);

    Assert.Equal(403, await page.SetTranscriptAsync(watch, deadline.Token));
    await page.UpdateAsync(sessions, [root, other], [root], deadline.Token);
    Assert.Equal(403, await page.SetTranscriptAsync(watch with { Command = 2, RequestId = Guid.NewGuid(), Root = other }, deadline.Token));
    Assert.Equal(403, await page.SetTranscriptAsync(watch with { Command = 3, RequestId = Guid.NewGuid(), Root = child }, deadline.Token));
    Assert.Equal(403, await page.SetTranscriptAsync(watch with { Command = 4, RequestId = Guid.NewGuid(), Root = null }, deadline.Token));
    watch = watch with { Command = 5, RequestId = Guid.NewGuid() };
    Assert.Equal(204, await page.SetTranscriptAsync(watch, deadline.Token));
    var snapshot = await ReadFrameAsync(page, "transcriptSnapshot", watch.RequestId, deadline.Token);
    Assert.Contains("answer", snapshot.GetRawText(), StringComparison.Ordinal);
    Assert.NotEmpty(snapshot.GetProperty("window").GetProperty("rows").EnumerateArray());
  }

  [Fact]
  public async Task RetainedChildBoardIsInvalidatedWhileWatchingAnotherSession() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    await using var sessions = new SessionManager(store, _ => throw new InvalidOperationException("No provider request."));
    await using var publisher = new TranscriptSyncPublisher(store, sessions, (_, error) => throw error, TimeSpan.FromHours(1));
    using var page = new SessionEventPage(sessions.BootId, _ => { }, transcriptPublisher: publisher);
    using var deadline = new CancellationTokenSource(TestAsync.TestTimeout);
    Guid root = (await sessions.CreatePrimaryAsync()).Id;
    Guid destination = (await sessions.CreatePrimaryAsync()).Id;
    Guid child = store.Sessions.CreateSubagent(Guid.NewGuid(), root, "child").Id;
    var run = TranscriptWorkFixture.Begin(store, child);
    Guid provider = TranscriptWorkFixture.StartRequest(store, run);
    Assert.True(store.LlmResponses.Append(run, new(provider, Guid.NewGuid(), 0, "provisional child", false)));
    await page.UpdateAsync(sessions, [root, destination], [root], deadline.Token);
    var watch = new TranscriptWatchRequest(TranscriptWatchRequest.CurrentVersion, child, Guid.NewGuid(),
        TranscriptWatchTarget.Tail, Command: 1, Root: root);
    Assert.Equal(204, await page.SetTranscriptAsync(watch, deadline.Token));
    var snapshot = await ReadFrameAsync(page, "transcriptSnapshot", watch.RequestId, deadline.Token);
    long[] ordinals = snapshot.GetProperty("window").GetProperty("rows").EnumerateArray()
        .Select(row => row.GetProperty("entryOrder").GetInt64()).ToArray();
    Assert.NotEmpty(ordinals);
    var next = new TranscriptWatchRequest(TranscriptWatchRequest.CurrentVersion, destination, Guid.NewGuid(),
        TranscriptWatchTarget.Tail, Command: 2,
        RetainedBoards: [new(child, snapshot.GetProperty("historyRevision").GetInt64(), ordinals, Root: root)]);
    Assert.Equal(204, await page.SetTranscriptAsync(next, deadline.Token));
    await ReadFrameAsync(page, "transcriptSnapshot", next.RequestId, deadline.Token);
    Assert.Equal((true, true), store.LlmResponses.DiscardProvisionalResponse(run, provider));
    publisher.Reconcile();
    var invalidation = await ReadFrameAsync(page, "transcriptInvalidate", next.RequestId, deadline.Token);
    Assert.Equal(child, Assert.Single(invalidation.GetProperty("invalidatedSessions").EnumerateArray()).GetGuid());
  }

  private static async Task<JsonElement> ReadFrameAsync(SessionEventPage page, string name, Guid request, CancellationToken cancellation) {
    while (true) {
      var next = await page.ReadNextAsync(cancellation);
      Assert.False(next.Closed);
      if (next.Transcript is not { } frame || frame.RequestId != request)
        continue;
      Assert.NotEqual("transcriptReset", frame.Frame.Name);
      if (frame.Frame.Name == name) {
        using var json = JsonDocument.Parse(frame.Frame.Body);
        return json.RootElement.Clone();
      }
    }
  }
}
