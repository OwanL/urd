using System.Text.Json;
using SkiaSharp;
using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.MarkdownRendering;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class TranscriptWatchPublisherTests {
  [Fact]
  public async Task TallWatchReceivesMoreDenseRowsWithoutWideningOrdinaryWatch() {
    await using var host = new TranscriptWatchFixture();
    var ordinary = host.Page;
    using var tall = new SessionEventPage(host.Sessions.BootId, _ => { }, transcriptPublisher: host.Publisher);
    Guid session = (await host.Sessions.CreatePrimaryAsync()).Id;
    var run = TranscriptWorkFixture.Begin(host.Store, session);
    Guid provider = TranscriptWorkFixture.StartRequest(host.Store, run);
    for (int index = 0; index < 50; index++)
      Assert.True(host.Store.LlmResponses.RecordToolCall(run, provider, $"call-{index}", "fake"));
    await ordinary.UpdateAsync(host.Sessions, [session], [session], host.Deadline.Token);
    await tall.UpdateAsync(host.Sessions, [session], [session], host.Deadline.Token);

    var small = new TranscriptWatchRequest(TranscriptWatchRequest.CurrentVersion, session, Guid.NewGuid(),
        TranscriptWatchTarget.Tail, ViewportHeight: 800, Command: 1);
    var large = small with { RequestId = Guid.NewGuid(), ViewportHeight = 1600 };
    Assert.Equal(204, await ordinary.SetTranscriptAsync(small, host.Deadline.Token));
    Assert.Equal(204, await tall.SetTranscriptAsync(large, host.Deadline.Token));

    long[] ordinaryRows = await ReadRowsAsync(ordinary, small.RequestId);
    long[] tallRows = await ReadRowsAsync(tall, large.RequestId);
    Assert.Equal(24, ordinaryRows.Length);
    Assert.Equal(48, tallRows.Length);
    Assert.Equal(ordinaryRows, tallRows.TakeLast(ordinaryRows.Length));
    Assert.Equal(tallRows.Order().Distinct(), tallRows);

    async Task<long[]> ReadRowsAsync(SessionEventPage page, Guid request) {
      var snapshot = await ReadFrameAsync(page, "transcriptSnapshot", request, host.Deadline.Token);
      return snapshot.GetProperty("window").GetProperty("rows").EnumerateArray()
          .Select(row => row.GetProperty("entryOrder").GetInt64()).ToArray();
    }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task ToolRowFactsPushWithoutChangingTheTranscriptCursor(bool rowSplices) {
    await using var host = new TranscriptWatchFixture(Timeout.InfiniteTimeSpan);
    var session = await host.Sessions.CreatePrimaryAsync();
    var run = TranscriptWorkFixture.Begin(host.Store, session.Id);
    Guid requestId = TranscriptWorkFixture.StartRequest(host.Store, run);
    const string callId = "fact-tool";
    var call = new LlmToolCall(callId, "fake", JsonSerializer.SerializeToElement(new { path = "before" }));
    Assert.True(host.Store.LlmResponses.Append(run, new(requestId, Guid.NewGuid(), 0, "working", true)));
    Assert.True(host.Store.LlmResponses.CompleteRequest(run,
        new(requestId, ExecutionOutcome.Completed, ToolCalls: [call])));

    var request = await WatchTailAsync(host, session.Id, rowSplices);
    JsonElement initial = await ReadFrameAsync(host.Page, "transcriptSnapshot", request.RequestId, host.Deadline.Token);
    Assert.False(initial.GetProperty("window").TryGetProperty("rowRange", out _));
    string watermark = initial.GetProperty("watermark").GetString()!;
    string rowStamp = initial.GetProperty("rowStamp").GetString()!;

    Assert.True(host.Store.Tools.TryStart(run, requestId, callId));
    session.PublishRowFactsDirty();
    JsonElement update = await ReadFrameAsync(host.Page, "transcriptDelta", request.RequestId, host.Deadline.Token);

    Assert.Equal(initial.GetProperty("sequence").GetInt64(), update.GetProperty("baseSequence").GetInt64());
    Assert.Equal(watermark, update.GetProperty("watermark").GetString());
    Assert.NotEqual(rowStamp, update.GetProperty("rowStamp").GetString());
    var window = update.GetProperty("window");
    Assert.Equal(rowSplices, window.TryGetProperty("rowRange", out _));
    int total = initial.GetProperty("window").GetProperty("rows").GetArrayLength();
    Assert.Equal(rowSplices ? 1 : total, window.GetProperty("rows").GetArrayLength());
  }

  [Fact]
  public async Task FreshSnapshotTakesOnlyExactScopedReferencesFromAnAuthorizedWatch() {
    await using var host = new TranscriptWatchFixture();
    Guid session = (await host.Sessions.CreatePrimaryAsync()).Id;
    TranscriptWorkFixture.Append(host.Store, session, toolCount: 0).Settle(host.Store);
    var request = new TranscriptWatchRequest(TranscriptWatchRequest.CurrentVersion, session, Guid.NewGuid(),
        TranscriptWatchTarget.Tail, Command: 1);
    Assert.Equal(403, await host.Page.SetTranscriptAsync(request, host.Deadline.Token));
    await host.Page.UpdateAsync(host.Sessions, [session], [session], host.Deadline.Token);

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
    Assert.Equal(403, await host.Page.SetTranscriptAsync(request with {
      Command = 6, RequestId = Guid.NewGuid(), Session = Guid.NewGuid(), RetainedBlocks = retained
    }, host.Deadline.Token));

    async Task<JsonElement> SnapshotAsync(TranscriptWatchRequest watch) {
      watch = watch with { RequestId = Guid.NewGuid() };
      Assert.True(watch.IsValid());
      Assert.Equal(204, await host.Page.SetTranscriptAsync(watch, host.Deadline.Token));
      return await ReadFrameAsync(host.Page, "transcriptSnapshot", watch.RequestId, host.Deadline.Token);
    }
  }

  [Fact]
  public void RetainedBlocksAreBoundedUniqueAndNotAcceptedOnClearOrV3() {
    var block = new TranscriptBlockVersion("id", "stamp");
    var request = new TranscriptWatchRequest(TranscriptWatchRequest.CurrentVersion, Guid.NewGuid(), Guid.NewGuid(),
        TranscriptWatchTarget.Tail, Command: 1, RetainedBlocks: new(0, 1, [block]));
    Assert.True(request.IsValid());
    Assert.False((request with { Version = 3 }).IsValid());
    var clear = new TranscriptWatchRequest(TranscriptWatchRequest.CurrentVersion, Command: 2);
    Assert.True(clear.IsValid());
    Assert.False((clear with { RetainedBlocks = request.RetainedBlocks }).IsValid());
    Assert.False((request with { RetainedBlocks = new(0, 1, [block, block]) }).IsValid());
    Assert.False((request with { RetainedBlocks = new(0, 1, Enumerable.Range(0, 97)
        .Select(index => block with { Id = index.ToString(System.Globalization.CultureInfo.InvariantCulture) }).ToArray()) }).IsValid());
  }

  [Fact]
  public async Task ReconciliationWitnessesFinalUpdateAndRetractsOldSourceWithoutReplay() {
    await using var host = new TranscriptWatchFixture(TimeSpan.FromMilliseconds(200));
    var session = await host.Sessions.CreatePrimaryAsync();
    var run = TranscriptWorkFixture.Begin(host.Store, session.Id);
    Guid provider = TranscriptWorkFixture.StartRequest(host.Store, run), message = Guid.NewGuid();
    Assert.True(host.Store.LlmResponses.Append(run, new(provider, message, 0, "original", false)));

    var request = await WatchTailAsync(host, session.Id, rowSplices: true);
    JsonElement initial = await ReadAsync("transcriptSnapshot", request.RequestId);
    long applied = initial.GetProperty("sequence").GetInt64();
    string? watermark = initial.GetProperty("watermark").GetString();
    Guid epoch = initial.GetProperty("epoch").GetGuid();
    Assert.Contains("original", initial.GetRawText(), StringComparison.Ordinal);

    // Direct storage writes have no session callback. Reconciliation checks the durable cursor.
    Assert.True(host.Store.LlmResponses.Append(run, new(provider, message, 1, " plus final text", true)));
    JsonElement delta;
    do {
      delta = await ReadAsync("transcriptDelta", request.RequestId);
      Assert.Equal(applied, delta.GetProperty("baseSequence").GetInt64());
      Assert.Equal(++applied, delta.GetProperty("sequence").GetInt64());
    } while (!delta.GetRawText().Contains("final text", StringComparison.Ordinal));
    Assert.Equal(epoch, delta.GetProperty("epoch").GetGuid());
    Assert.NotEqual(watermark, delta.GetProperty("watermark").GetString());
    Assert.True(delta.GetProperty("replaceRange").GetProperty("start").GetInt32() > 0);
    var window = delta.GetProperty("window");
    Assert.True(window.GetProperty("rowRange").GetProperty("start").GetInt32() > 0);
    Assert.True(window.GetProperty("rows").GetArrayLength() < initial.GetProperty("window").GetProperty("rows").GetArrayLength());

    JsonElement heartbeat = await ReadAsync("transcriptHeartbeat", request.RequestId);
    Assert.Equal(applied, heartbeat.GetProperty("sequence").GetInt64());
    Assert.Equal(delta.GetProperty("watermark").GetString(), heartbeat.GetProperty("watermark").GetString());

    Assert.Equal((true, true), host.Store.LlmResponses.DiscardProvisionalResponse(run, provider));
    Assert.True(host.Store.LlmResponses.Append(run, new(provider, Guid.NewGuid(), 0, "replacement", true)));
    JsonElement reset = await ReadAsync("transcriptReset", request.RequestId);
    Assert.Equal("historyChanged", reset.GetProperty("reason").GetString());

    Guid next = Guid.NewGuid();
    Assert.Equal(204, await host.Page.SetTranscriptAsync(request with { RequestId = next, Command = 2 }, host.Deadline.Token));
    JsonElement snapshot = await ReadAsync("transcriptSnapshot", next);
    Assert.NotEqual(epoch, snapshot.GetProperty("epoch").GetGuid());
    Assert.False(snapshot.TryGetProperty("baseSequence", out _));
    Assert.Contains("replacement", snapshot.GetRawText(), StringComparison.Ordinal);
    Assert.DoesNotContain("original", snapshot.GetRawText(), StringComparison.Ordinal);

    Task<JsonElement> ReadAsync(string name, Guid id) => ReadFrameAsync(host.Page, name, id, host.Deadline.Token);
  }

  [Fact]
  public async Task StoredMarkdownImageUpdatesSettledWatchWithoutReconciliationHeartbeat() {
    await using var host = new TranscriptWatchFixture();
    var session = await host.Sessions.CreatePrimaryAsync();
    var run = TranscriptWorkFixture.Begin(host.Store, session.Id);
    Guid provider = TranscriptWorkFixture.StartRequest(host.Store, run), message = Guid.NewGuid();
    const string destination = "preview.png";
    var chunk = new LlmResponseChunk(provider, message, 0, $"![preview]({destination})", true);
    Assert.True(host.Store.LlmResponses.Append(run, chunk));
    Assert.True(host.Store.LlmResponses.CompleteRequest(run, new(provider, ExecutionOutcome.Completed)));
    Assert.Equal(ExecutionOutcome.Completed, host.Store.SessionExecutions.TryFinish(session.Id, run.ExecutionId,
        ExecutionOutcome.Completed, canStartQueuedInput: false).Result!.Outcome);

    var request = await WatchTailAsync(host, session.Id);
    var initial = await ReadFrameAsync(host.Page, "transcriptSnapshot", request.RequestId, host.Deadline.Token);
    Assert.Empty(ManagedImages(initial));

    // Hold back the import until the watch has already published the final text.
    string directory = Path.GetDirectoryName(host.Store.DatabasePath)!;
    using var bitmap = new SKBitmap(20, 10);
    using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
    await File.WriteAllBytesAsync(Path.Combine(directory, destination), png.ToArray(), host.Deadline.Token);
    var observer = host.Store.MarkdownImageImports.ObserveExecution(run, directory);
    observer.Observe(chunk);
    await observer.JoinAsync().WaitAsync(host.Deadline.Token);
    var messageRef = new MessageRef(run.ExecutionId, message, MessageRole.Assistant, run.HistoryRevision);
    string key = MarkdownImageTarget.FromDestination(destination)!.Key;
    Assert.NotNull(await session.Transcript.ReadMarkdownImageAsync(messageRef, key, host.Deadline.Token));

    var delta = await ReadFrameAsync(host.Page, "transcriptDelta", request.RequestId, host.Deadline.Token);
    Assert.Equal(initial.GetProperty("epoch").GetGuid(), delta.GetProperty("epoch").GetGuid());
    Assert.Equal(initial.GetProperty("sequence").GetInt64(), delta.GetProperty("baseSequence").GetInt64());
    Assert.Equal(initial.GetProperty("watermark").GetString(), delta.GetProperty("watermark").GetString());
    Assert.Empty(delta.GetProperty("window").GetProperty("blocks").EnumerateArray());
    var image = Assert.Single(ManagedImages(delta));
    Assert.Equal(key, image.GetProperty("key").GetString());
    Assert.Equal(png.Size, image.GetProperty("byteLength").GetInt64());
    Assert.Equal(20, image.GetProperty("width").GetInt32());
    Assert.Equal(10, image.GetProperty("height").GetInt32());

    JsonElement.ArrayEnumerator ManagedImages(JsonElement frame) => Assert.Single(
        frame.GetProperty("window").GetProperty("rows").EnumerateArray(),
        row => row.GetProperty("entry").GetProperty("entry").GetProperty("entryId").GetGuid() == message)
        .GetProperty("managedImages").EnumerateArray();
  }

  [Fact]
  public async Task ReadyPrefixIsReconciledWhenBackgroundFormattingCompletes() {
    using var database = new TemporaryDatabase();
    using var store = TestStore.Open(database);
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
    var request = new TranscriptWatchRequest(TranscriptWatchRequest.CurrentVersion, session.Id, Guid.NewGuid(),
        TranscriptWatchTarget.Tail, Command: 1);
    Assert.Equal(204, await page.SetTranscriptAsync(request, deadline.Token));
    var initial = await ReadFrameAsync(page, "transcriptSnapshot", request.RequestId, deadline.Token);
    Assert.Contains("initial prefix", initial.GetRawText(), StringComparison.Ordinal);

    try {
      // Exceed the 32 KiB formatting threshold without exceeding the 16 KiB chunk limit.
      for (int index = 1; index <= 3; index++)
        Assert.True(store.LlmResponses.Append(run, new(provider, message, index,
            new string('x', 11_000) + (index == 3 ? " completion-marker" : ""), false)));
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
  public async Task CommittedRetractionInvalidatesRetainedBoardEvenAfterUnavailableSeek() {
    await using var host = new TranscriptWatchFixture();
    Guid displayed = (await host.Sessions.CreatePrimaryAsync()).Id;
    Guid destination = (await host.Sessions.CreatePrimaryAsync()).Id;
    var run = TranscriptWorkFixture.Begin(host.Store, displayed);
    Guid provider = TranscriptWorkFixture.StartRequest(host.Store, run);
    Assert.True(host.Store.LlmResponses.Append(run, new(provider, Guid.NewGuid(), 0, "provisional", false)));

    await host.Page.UpdateAsync(host.Sessions, [displayed, destination], [displayed], host.Deadline.Token);
    var request = new TranscriptWatchRequest(TranscriptWatchRequest.CurrentVersion, displayed, Guid.NewGuid(),
        TranscriptWatchTarget.Tail, Command: 1);
    Assert.Equal(204, await host.Page.SetTranscriptAsync(request, host.Deadline.Token));
    var snapshot = await ReadFrameAsync(host.Page, "transcriptSnapshot", request.RequestId, host.Deadline.Token);
    long[] ordinals = snapshot.GetProperty("window").GetProperty("rows").EnumerateArray()
        .Select(row => row.GetProperty("entryOrder").GetInt64()).ToArray();
    var missing = new TranscriptEntryRef(Guid.NewGuid(), Guid.NewGuid(), TranscriptEntryKind.Text, 0);
    var seek = request with { Command = 2, RequestId = Guid.NewGuid(), Session = destination,
      Target = new("anchor", missing, 0), RetainedBoards = [new(displayed, 0, ordinals)] };
    Assert.Equal(204, await host.Page.SetTranscriptAsync(seek, host.Deadline.Token));
    var reset = await ReadFrameAsync(host.Page, "transcriptReset", seek.RequestId, host.Deadline.Token);
    Assert.Equal("targetUnavailable", reset.GetProperty("reason").GetString());

    Assert.Equal((true, true), host.Store.LlmResponses.DiscardProvisionalResponse(run, provider));
    var retract = await ReadFrameAsync(host.Page, "transcriptInvalidate", seek.RequestId, host.Deadline.Token);
    Assert.Equal(displayed, Assert.Single(retract.GetProperty("invalidatedSessions").EnumerateArray()).GetGuid());
  }

  private static async Task<TranscriptWatchRequest> WatchTailAsync(TranscriptWatchFixture host, Guid session, bool rowSplices = false) {
    await host.Page.UpdateAsync(host.Sessions, [session], [session], host.Deadline.Token);
    var request = new TranscriptWatchRequest(TranscriptWatchRequest.CurrentVersion, session, Guid.NewGuid(),
        TranscriptWatchTarget.Tail, Command: 1, RowSplices: rowSplices);
    Assert.Equal(204, await host.Page.SetTranscriptAsync(request, host.Deadline.Token));
    return request;
  }

  private static Task<JsonElement> ReadFrameAsync(SessionEventPage page, string name, Guid id, CancellationToken cancellation) =>
      TranscriptWatchFixture.ReadFrameAsync(page, name, id, cancellation, singlePart: true);
}
