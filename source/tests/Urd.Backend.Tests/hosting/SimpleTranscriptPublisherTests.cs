using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class SimpleTranscriptPublisherTests {
  [Fact]
  public async Task TallWatchReceivesMoreDenseRowsWithoutWideningOrdinaryWatch() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    await using var sessions = new SessionManager(store, _ => throw new InvalidOperationException("No provider request."));
    await using var publisher = new TranscriptSyncPublisher(store, sessions, (_, error) => throw error, TimeSpan.FromHours(1));
    using var ordinary = new SessionEventPage(sessions.BootId, _ => { }, transcriptPublisher: publisher);
    using var tall = new SessionEventPage(sessions.BootId, _ => { }, transcriptPublisher: publisher);
    using var deadline = new CancellationTokenSource(TestAsync.TestTimeout);
    Guid session = (await sessions.CreatePrimaryAsync()).Id;
    for (int index = 0; index < 28; index++)
      TranscriptWorkFixture.Append(store, session, toolCount: 0).Settle(store);
    await ordinary.UpdateAsync(sessions, [session], [session], deadline.Token);
    await tall.UpdateAsync(sessions, [session], [session], deadline.Token);

    var small = new TranscriptWatchRequest(TranscriptWatchRequest.SimpleVersion, session, Guid.NewGuid(),
        TranscriptWatchTarget.Tail, ViewportHeight: 800, Command: 1);
    var large = small with { RequestId = Guid.NewGuid(), ViewportHeight = 1600 };
    Assert.Equal(204, await ordinary.SetSimpleTranscriptAsync(small, deadline.Token));
    Assert.Equal(204, await tall.SetSimpleTranscriptAsync(large, deadline.Token));

    long[] ordinaryRows = await ReadRowsAsync(ordinary, small.RequestId);
    long[] tallRows = await ReadRowsAsync(tall, large.RequestId);
    Assert.Equal(24, ordinaryRows.Length);
    Assert.Equal(48, tallRows.Length);
    Assert.Equal(ordinaryRows, tallRows.TakeLast(ordinaryRows.Length));
    Assert.Equal(tallRows.Order().Distinct(), tallRows);

    async Task<long[]> ReadRowsAsync(SessionEventPage page, Guid request) {
      var rows = new List<long>();
      int parts = 0;
      do {
        var next = await page.ReadNextAsync(deadline.Token);
        Assert.False(next.Closed);
        if (next.Transcript is not { } frame || frame.RequestId != request)
          continue;
        Assert.Equal("transcriptSnapshot", frame.Frame.Name);
        using var json = JsonDocument.Parse(frame.Frame.Body);
        var body = json.RootElement;
        if (body.GetProperty("partIndex") is { ValueKind: JsonValueKind.Number } index)
          Assert.Equal(parts, index.GetInt32());
        parts++;
        rows.AddRange(body.GetProperty("window").GetProperty("rows").EnumerateArray()
            .Select(row => row.GetProperty("entryOrder").GetInt64()));
        if (parts == (body.GetProperty("partCount") is { ValueKind: JsonValueKind.Number } count ? count.GetInt32() : 1))
          return rows.ToArray();
      } while (parts < 16);
      throw new InvalidOperationException("Snapshot part limit exceeded.");
    }
  }

  [Fact]
  public async Task FreshSimpleSnapshotTakesOnlyExactScopedReferencesFromAnAuthorizedWatch() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    await using var sessions = new SessionManager(store, _ => throw new InvalidOperationException("No provider request."));
    await using var publisher = new TranscriptSyncPublisher(store, sessions, (_, error) => throw error, TimeSpan.FromHours(1));
    using var page = new SessionEventPage(sessions.BootId, _ => { }, transcriptPublisher: publisher);
    using var deadline = new CancellationTokenSource(TestAsync.TestTimeout);
    Guid session = (await sessions.CreatePrimaryAsync()).Id;
    TranscriptWorkFixture.Append(store, session, toolCount: 0).Settle(store);
    var request = new TranscriptWatchRequest(TranscriptWatchRequest.SimpleVersion, session, Guid.NewGuid(),
        TranscriptWatchTarget.Tail, Command: 1);
    Assert.Equal(403, await page.SetSimpleTranscriptAsync(request, deadline.Token));
    await page.UpdateAsync(sessions, [session], [session], deadline.Token);

    var cold = await SnapshotAsync(request with { Command = 2 });
    var blocks = cold.GetProperty("window").GetProperty("blocks").EnumerateArray().ToArray();
    Assert.True(blocks.Length > 1);
    Assert.All(blocks, block => Assert.True(block.TryGetProperty("kind", out _)));
    var versions = blocks.Select(block => new TranscriptBlockVersion(block.GetProperty("id").GetString()!,
        block.GetProperty("contentStamp").GetString()!)).ToArray();
    var retained = new TranscriptRetainedBlocks(cold.GetProperty("historyRevision").GetInt64(),
        cold.GetProperty("formatterVersion").GetInt32(), versions);
    var warm = await SnapshotAsync(request with { Command = 3, RetainedBlocks = retained });
    Assert.NotEqual(cold.GetProperty("epoch").GetGuid(), warm.GetProperty("epoch").GetGuid());
    Assert.False(warm.TryGetProperty("baseSequence", out _));
    Assert.Equal(cold.GetProperty("rowStamp").GetString(), warm.GetProperty("rowStamp").GetString());
    Assert.Equal(cold.GetProperty("window").GetProperty("rows").GetRawText(), warm.GetProperty("window").GetProperty("rows").GetRawText());
    Assert.All(warm.GetProperty("window").GetProperty("blocks").EnumerateArray(), block =>
        Assert.False(block.TryGetProperty("kind", out _)));

    var mixed = retained with { Blocks = [versions[0] with { ContentStamp = "stale" }, .. versions.Skip(1)] };
    var next = await SnapshotAsync(request with { Command = 4, RetainedBlocks = mixed });
    Assert.Equal(blocks[0].GetRawText(), next.GetProperty("window").GetProperty("blocks")[0].GetRawText());
    Assert.All(next.GetProperty("window").GetProperty("blocks").EnumerateArray().Skip(1), block =>
        Assert.False(block.TryGetProperty("kind", out _)));

    var stale = await SnapshotAsync(request with { Command = 5, RetainedBlocks = retained with { FormatterVersion = retained.FormatterVersion + 1 } });
    Assert.All(stale.GetProperty("window").GetProperty("blocks").EnumerateArray(), block =>
        Assert.True(block.TryGetProperty("kind", out _)));
    Assert.Equal(403, await page.SetSimpleTranscriptAsync(request with {
      Command = 6, RequestId = Guid.NewGuid(), Session = Guid.NewGuid(), RetainedBlocks = retained
    }, deadline.Token));

    async Task<JsonElement> SnapshotAsync(TranscriptWatchRequest watch) {
      watch = watch with { RequestId = Guid.NewGuid() };
      Assert.True(watch.IsValid());
      Assert.Equal(204, await page.SetSimpleTranscriptAsync(watch, deadline.Token));
      return await ReadFrameAsync(page, "transcriptSnapshot", watch.RequestId, deadline.Token);
    }
  }

  [Fact]
  public void RetainedBlocksAreBoundedUniqueAndOnlyAllowedOnSimpleWatches() {
    var block = new TranscriptBlockVersion("id", "stamp");
    var request = new TranscriptWatchRequest(TranscriptWatchRequest.SimpleVersion, Guid.NewGuid(), Guid.NewGuid(),
        TranscriptWatchTarget.Tail, Command: 1, RetainedBlocks: new(0, 1, [block]));
    Assert.True(request.IsValid());
    Assert.False((request with { Version = TranscriptWatchRequest.CurrentVersion }).IsValid());
    var clear = new TranscriptWatchRequest(TranscriptWatchRequest.SimpleVersion, Command: 2);
    Assert.True(clear.IsValid());
    Assert.False((clear with { RetainedBlocks = request.RetainedBlocks }).IsValid());
    Assert.False((request with { RetainedBlocks = new(0, 1, [block, block]) }).IsValid());
    Assert.False((request with { RetainedBlocks = new(0, 1, Enumerable.Range(0, 97)
        .Select(index => block with { Id = index.ToString(System.Globalization.CultureInfo.InvariantCulture) }).ToArray()) }).IsValid());
  }

  [Fact]
  public async Task ReconciliationWitnessesFinalUpdateAndRetractsOldSourceWithoutReplay() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    await using var sessions = new SessionManager(store, _ => throw new InvalidOperationException("No provider request."));
    await using var publisher = new TranscriptSyncPublisher(store, sessions, (_, error) => throw error, TimeSpan.FromSeconds(1));
    using var page = new SessionEventPage(sessions.BootId, _ => { }, transcriptPublisher: publisher);
    using var deadline = new CancellationTokenSource(TestAsync.TestTimeout);
    var session = await sessions.CreatePrimaryAsync();
    var run = TranscriptWorkFixture.Begin(store, session.Id);
    Guid provider = TranscriptWorkFixture.StartRequest(store, run), message = Guid.NewGuid();
    Assert.True(store.LlmResponses.Append(run, new(provider, message, 0, "original", false)));

    await page.UpdateAsync(sessions, [session.Id], [session.Id], deadline.Token);
    var request = new TranscriptWatchRequest(TranscriptWatchRequest.SimpleVersion, session.Id, Guid.NewGuid(),
        TranscriptWatchTarget.Tail, Command: 1);
    Assert.Equal(204, await page.SetSimpleTranscriptAsync(request, deadline.Token));
    JsonElement initial = await ReadAsync("transcriptSnapshot", request.RequestId);
    long applied = initial.GetProperty("sequence").GetInt64();
    string? watermark = initial.GetProperty("watermark").GetString();
    Guid epoch = initial.GetProperty("epoch").GetGuid();
    Assert.Contains("original", initial.GetRawText(), StringComparison.Ordinal);

    // Direct storage writes have no session callback. Reconciliation checks the durable cursor.
    Assert.True(store.LlmResponses.Append(run, new(provider, message, 1, " plus final text", true)));
    JsonElement delta;
    do {
      delta = await ReadAsync("transcriptDelta", request.RequestId);
      Assert.Equal(applied, delta.GetProperty("baseSequence").GetInt64());
      Assert.Equal(++applied, delta.GetProperty("sequence").GetInt64());
    } while (!delta.GetRawText().Contains("final text", StringComparison.Ordinal));
    Assert.Equal(epoch, delta.GetProperty("epoch").GetGuid());
    Assert.NotEqual(watermark, delta.GetProperty("watermark").GetString());
    Assert.True(delta.GetProperty("replaceRange").GetProperty("start").GetInt32() > 0);

    JsonElement heartbeat = await ReadAsync("transcriptHeartbeat", request.RequestId);
    Assert.Equal(applied, heartbeat.GetProperty("sequence").GetInt64());
    Assert.Equal(delta.GetProperty("watermark").GetString(), heartbeat.GetProperty("watermark").GetString());

    Assert.Equal((true, true), store.LlmResponses.DiscardProvisionalResponse(run, provider));
    Assert.True(store.LlmResponses.Append(run, new(provider, Guid.NewGuid(), 0, "replacement", true)));
    JsonElement reset = await ReadAsync("transcriptReset", request.RequestId);
    Assert.Equal("historyChanged", reset.GetProperty("reason").GetString());

    Guid next = Guid.NewGuid();
    Assert.Equal(204, await page.SetSimpleTranscriptAsync(request with { RequestId = next, Command = 2 }, deadline.Token));
    JsonElement snapshot = await ReadAsync("transcriptSnapshot", next);
    Assert.NotEqual(epoch, snapshot.GetProperty("epoch").GetGuid());
    Assert.False(snapshot.TryGetProperty("baseSequence", out _));
    Assert.Contains("replacement", snapshot.GetRawText(), StringComparison.Ordinal);
    Assert.DoesNotContain("original", snapshot.GetRawText(), StringComparison.Ordinal);

    Task<JsonElement> ReadAsync(string name, Guid id) => ReadFrameAsync(page, name, id, deadline.Token);
  }

  [Fact]
  public async Task ReadyPrefixIsReconciledWhenBackgroundFormattingCompletes() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    await using var sessions = new SessionManager(store, _ => throw new InvalidOperationException("No provider request."));
    using var started = new ManualResetEventSlim();
    using var release = new ManualResetEventSlim();
    await using var publisher = new TranscriptSyncPublisher(store, sessions, (_, error) => throw error, TimeSpan.FromHours(1),
        beforeFormatting: (_, background, cancellation) => {
          if (background) {
            started.Set();
            release.Wait(cancellation);
          }
        });
    using var page = new SessionEventPage(sessions.BootId, _ => { }, transcriptPublisher: publisher);
    using var deadline = new CancellationTokenSource(TestAsync.TestTimeout);
    var session = await sessions.CreatePrimaryAsync();
    var run = TranscriptWorkFixture.Begin(store, session.Id);
    Guid provider = TranscriptWorkFixture.StartRequest(store, run), message = Guid.NewGuid();
    Assert.True(store.LlmResponses.Append(run, new(provider, message, 0, "initial prefix", false)));
    await page.UpdateAsync(sessions, [session.Id], [session.Id], deadline.Token);
    var request = new TranscriptWatchRequest(TranscriptWatchRequest.SimpleVersion, session.Id, Guid.NewGuid(),
        TranscriptWatchTarget.Tail, Command: 1);
    Assert.Equal(204, await page.SetSimpleTranscriptAsync(request, deadline.Token));
    var initial = await ReadFrameAsync(page, "transcriptSnapshot", request.RequestId, deadline.Token);
    Assert.Contains("initial prefix", initial.GetRawText(), StringComparison.Ordinal);

    try {
      for (int index = 1; index <= 3; index++)
        Assert.True(store.LlmResponses.Append(run, new(provider, message, index,
            new string('x', 14_000) + (index == 3 ? " completion-marker" : ""), false)));
      publisher.Reconcile();
      Assert.True(started.Wait(TestAsync.TestTimeout));
      var prefix = await ReadFrameAsync(page, "transcriptDelta", request.RequestId, deadline.Token);
      Assert.DoesNotContain("completion-marker", prefix.GetRawText(), StringComparison.Ordinal);
      release.Set();
      bool completed = false;
      while (!completed) {
        var next = await page.ReadNextAsync(deadline.Token);
        Assert.False(next.Closed);
        if (next.Transcript is { } frame && frame.RequestId == request.RequestId && frame.Frame.Name == "transcriptDelta")
          completed = System.Text.Encoding.UTF8.GetString(frame.Frame.Body).Contains("completion-marker", StringComparison.Ordinal);
      }
    } finally {
      release.Set();
    }
  }

  [Fact]
  public async Task UnavailableSeekStillFencesRetainedBoardOnAnotherChat() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    await using var sessions = new SessionManager(store, _ => throw new InvalidOperationException("No provider request."));
    await using var publisher = new TranscriptSyncPublisher(store, sessions, (_, error) => throw error, TimeSpan.FromHours(1));
    using var page = new SessionEventPage(sessions.BootId, _ => { }, transcriptPublisher: publisher);
    using var deadline = new CancellationTokenSource(TestAsync.TestTimeout);
    Guid displayed = (await sessions.CreatePrimaryAsync()).Id;
    Guid destination = (await sessions.CreatePrimaryAsync()).Id;
    var run = TranscriptWorkFixture.Begin(store, displayed);
    Guid provider = TranscriptWorkFixture.StartRequest(store, run);
    Assert.True(store.LlmResponses.Append(run, new(provider, Guid.NewGuid(), 0, "provisional", false)));

    await page.UpdateAsync(sessions, [displayed, destination], [displayed], deadline.Token);
    var request = new TranscriptWatchRequest(TranscriptWatchRequest.SimpleVersion, displayed, Guid.NewGuid(),
        TranscriptWatchTarget.Tail, Command: 1);
    Assert.Equal(204, await page.SetSimpleTranscriptAsync(request, deadline.Token));
    var snapshot = await ReadFrameAsync(page, "transcriptSnapshot", request.RequestId, deadline.Token);
    long[] ordinals = snapshot.GetProperty("window").GetProperty("rows").EnumerateArray()
        .Select(row => row.GetProperty("entryOrder").GetInt64()).ToArray();
    var missing = new TranscriptEntryRef(Guid.NewGuid(), Guid.NewGuid(), TranscriptEntryKind.Text, 0);
    var seek = request with { Command = 2, RequestId = Guid.NewGuid(), Session = destination,
      Target = new("anchor", missing, 0), RetainedBoards = [new(displayed, 0, ordinals)] };
    Assert.Equal(204, await page.SetSimpleTranscriptAsync(seek, deadline.Token));
    var reset = await ReadFrameAsync(page, "transcriptReset", seek.RequestId, deadline.Token);
    Assert.Equal("targetUnavailable", reset.GetProperty("reason").GetString());

    Assert.Equal((true, true), store.LlmResponses.DiscardProvisionalResponse(run, provider));
    publisher.Reconcile();
    var retract = await ReadFrameAsync(page, "transcriptInvalidate", seek.RequestId, deadline.Token);
    Assert.Equal(displayed, Assert.Single(retract.GetProperty("invalidatedSessions").EnumerateArray()).GetGuid());
  }

  private static async Task<JsonElement> ReadFrameAsync(SessionEventPage page, string name, Guid id, CancellationToken cancellation) {
    while (true) {
      var next = await page.ReadNextAsync(cancellation);
      Assert.False(next.Closed);
      if (next.Transcript is not { } frame || frame.RequestId != id)
        continue;
      if (name != "transcriptReset")
        Assert.NotEqual("transcriptReset", frame.Frame.Name);
      if (frame.Frame.Name == name) {
        using JsonDocument json = JsonDocument.Parse(frame.Frame.Body);
        var parts = json.RootElement.GetProperty("partCount");
        if (parts.ValueKind != JsonValueKind.Null)
          Assert.Equal(1, parts.GetInt32());
        return json.RootElement.Clone();
      }
    }
  }
}
