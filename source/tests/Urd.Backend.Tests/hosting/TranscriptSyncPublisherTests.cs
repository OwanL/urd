using System.Text.Json;
using System.Threading.Channels;
using Urd.Backend.Tests.Support;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.TranscriptProjection;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class TranscriptSyncPublisherTests {
  [Fact]
  public async Task HeartbeatRepairsSilentDurableAdvanceAndFencesRetractionReplay() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    await using var sessions = new SessionManager(store, _ => throw new InvalidOperationException("No provider request."));
    PrimarySession session = await sessions.CreatePrimaryAsync();
    var run = TranscriptWorkFixture.Begin(store, session.Id);
    Guid request = TranscriptWorkFixture.StartRequest(store, run), reply = Guid.NewGuid();
    Assert.True(store.LlmResponses.Append(run, new(request, reply, 0, "committed first", false)));

    await using var publisher = new TranscriptSyncPublisher(store, sessions,
        (_, error) => throw new InvalidOperationException("Unexpected transcript read failure.", error), TimeSpan.FromMilliseconds(100));
    using var page = new SessionEventPage(sessions.BootId, _ => { }, transcriptPublisher: publisher);
    using var deadline = new CancellationTokenSource(TestAsync.TestTimeout);
    var watch = new TranscriptWatchRequest(TranscriptWatchRequest.CurrentVersion, session.Id, Guid.NewGuid(), TranscriptWatchTarget.Tail);
    Assert.True(page.SetTranscript(watch));
    JsonElement initial = await ReadAsync("transcriptSnapshot");
    long source = initial.GetProperty("window").GetProperty("state").GetProperty("positionVersion").GetInt64();
    long sequence = initial.GetProperty("sequence").GetInt64();

    // Deliberately write through storage directly so the publisher receives no live hint.
    Assert.True(store.LlmResponses.Append(run, new(request, reply, 1, " and unannounced final", true)));
    JsonElement progress = await ReadAsync("transcriptDelta");
    Assert.Equal(sequence + 1, progress.GetProperty("sequence").GetInt64());
    Assert.True(progress.GetProperty("window").GetProperty("state").GetProperty("positionVersion").GetInt64() > source);
    Assert.Contains("unannounced final", progress.GetRawText(), StringComparison.Ordinal);
    Assert.True(progress.GetProperty("replaceRange").GetProperty("start").GetInt32() > 0,
        "unchanged prefix is implicit in the shared tail journal");
    JsonElement heartbeat = await ReadAsync("transcriptHeartbeat");
    Assert.Equal(progress.GetProperty("sequence").GetInt64(), heartbeat.GetProperty("sequence").GetInt64());

    Assert.Equal((true, true), store.LlmResponses.DiscardProvisionalResponse(run, request));
    Assert.True(store.LlmResponses.Append(run, new(request, Guid.NewGuid(), 0, "durable replacement", true)));
    JsonElement retracted = await ReadAsync("transcriptReset");
    Assert.Equal("historyChanged", retracted.GetProperty("reason").GetString());
    Guid epoch = retracted.GetProperty("epoch").GetGuid();
    Assert.NotEqual(initial.GetProperty("epoch").GetGuid(), epoch);
    Assert.True(page.SetTranscript(watch with { RequestId = Guid.NewGuid(),
      Resume = new(initial.GetProperty("epoch").GetGuid(), 0, sequence) }));
    Assert.Equal("replayExpired", (await ReadAsync("transcriptReset")).GetProperty("reason").GetString());
    Assert.True(page.SetTranscript(watch with { RequestId = Guid.NewGuid() }));
    JsonElement replaced = await ReadAsync("transcriptSnapshot");
    Assert.Equal(epoch, replaced.GetProperty("epoch").GetGuid());
    Assert.Contains("durable replacement", replaced.GetRawText(), StringComparison.Ordinal);
    Assert.DoesNotContain("unannounced final", replaced.GetRawText(), StringComparison.Ordinal);

    async Task<JsonElement> ReadAsync(string name) {
      while (true) {
        var next = await page.ReadNextAsync(deadline.Token);
        Assert.False(next.Closed);
        TranscriptPageFrame frame = Assert.IsType<TranscriptPageFrame>(next.Transcript);
        if (name != "transcriptReset")
          Assert.NotEqual("transcriptReset", frame.Frame.Name);
        if (frame.Frame.Name == name) {
          using JsonDocument data = JsonDocument.Parse(frame.Frame.Body);
          return data.RootElement.Clone();
        }
      }
    }
  }

  [Fact]
  public async Task SharedReplayGrantsOnlyItsOwnWatchAndSilentRetractionFencesAnInFlightRead() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    await using var sessions = new SessionManager(store, _ => throw new InvalidOperationException("No provider request."));
    await using var publisher = new TranscriptSyncPublisher(store, sessions,
        (_, problem) => throw problem, TimeSpan.FromHours(1));
    using var deadline = new CancellationTokenSource(TestAsync.TestTimeout);
    Guid chat = (await sessions.CreatePrimaryAsync()).Id;
    var request = new TranscriptWatchRequest(TranscriptWatchRequest.CurrentVersion, chat, Guid.NewGuid(), TranscriptWatchTarget.Tail);
    using var original = Page();
    Assert.True(original.SetTranscript(request));
    var snapshot = await Read(original, "transcriptSnapshot");
    Assert.Null(snapshot.Frame.Support);
    using var data = JsonDocument.Parse(snapshot.Frame.Body);
    var root = data.RootElement;
    var resume = new TranscriptResumeCursor(root.GetProperty("epoch").GetGuid(), root.GetProperty("historyRevision").GetInt64(),
        root.GetProperty("sequence").GetInt64());

    var run = TranscriptWorkFixture.Begin(store, chat);
    Guid provider = TranscriptWorkFixture.StartRequest(store, run);
    Guid reply = Guid.NewGuid();
    Assert.True(store.LlmResponses.Append(run, new(provider, reply, 0, $"```{new string('r', 7000)}\ncode\n", false)));
    publisher.Reconcile();
    var delta = await Read(original, "transcriptDelta");
    var descriptor = Assert.IsType<TranscriptSupportDescriptor>(delta.Frame.Support);
    using var replay = Page();
    var resumed = request with { RequestId = Guid.NewGuid(), Resume = resume };
    Assert.True(replay.SetTranscript(resumed));
    Assert.Equal(descriptor, (await Read(replay, "transcriptDelta")).Frame.Support);

    using var folded = Page();
    var personal = resumed with { RequestId = Guid.NewGuid(), OpenWork = [run.ExecutionId] };
    Assert.True(folded.SetTranscript(personal));
    var foldedDescriptor = Assert.IsType<TranscriptSupportDescriptor>((await Read(folded, "transcriptSnapshot")).Frame.Support);
    Assert.NotEqual(descriptor.Id, foldedDescriptor.Id);
    Assert.Equal(TranscriptSupportFailure.Missing, folded.OpenTranscriptSupport(personal.RequestId, descriptor.Id).Failure);
    Assert.Equal(TranscriptSupportFailure.Missing, replay.OpenTranscriptSupport(resumed.RequestId, foldedDescriptor.Id).Failure);

    var authorized = replay.OpenTranscriptSupport(resumed.RequestId, descriptor.Id);
    using var lease = Assert.IsType<TranscriptSupportLease>(authorized.Lease);
    Assert.True(store.LlmResponses.Append(run, new(provider, reply, 1, "more code\n", false)));
    Assert.Null(lease.IsCurrent()); // An ordinary append does not retract the replayed owner.
    using var stream = new HeldWrite();
    Task<bool> sending = lease.WriteAsync(stream, deadline.Token);
    await stream.Entered.Task.WaitAsync(deadline.Token);
    // Bypass live callbacks: only authoritative storage and the final-write fence can see this.
    Assert.Equal((true, true), store.LlmResponses.DiscardProvisionalResponse(run, provider));
    stream.Release.TrySetResult();
    Assert.False(await sending.WaitAsync(deadline.Token));
    Assert.True(stream.Length < descriptor.ByteLength);
    Assert.Equal(TranscriptSupportFailure.HistoryChanged, replay.OpenTranscriptSupport(resumed.RequestId, descriptor.Id).Failure);

    SessionEventPage Page() => new(sessions.BootId, _ => { }, transcriptPublisher: publisher);
    async Task<TranscriptPageFrame> Read(SessionEventPage page, string name) {
      while (true) {
        var frame = Assert.IsType<TranscriptPageFrame>((await page.ReadNextAsync(deadline.Token)).Transcript);
        Assert.NotEqual("transcriptReset", frame.Frame.Name);
        if (frame.Frame.Name == name)
          return frame;
      }
    }
  }

  private sealed class HeldWrite : MemoryStream {
    internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) {
      if (Entered.TrySetResult())
        await Release.Task.WaitAsync(cancellationToken);
      await base.WriteAsync(buffer, cancellationToken);
    }
  }

  [Fact]
  public async Task ExactCompletionReconcilesTailAndSeekWithoutAnotherWriteOrBlockingOtherWatches() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    await using var sessions = new SessionManager(store, _ => throw new InvalidOperationException("No provider request."));
    var worker = new HeldExactWorker();
    await using var publisher = new TranscriptSyncPublisher(store, sessions,
        (_, error) => throw new InvalidOperationException("Unexpected transcript read failure.", error), TimeSpan.FromHours(1), worker);
    using var deadline = new CancellationTokenSource(TestAsync.TestTimeout);
    Guid first = (await sessions.CreatePrimaryAsync()).Id;
    Guid second = (await sessions.CreatePrimaryAsync()).Id;
    Guid other = (await sessions.CreatePrimaryAsync()).Id;
    using var tailPage = Page();
    using var seekPage = Page();
    using var otherPage = Page();
    var tail = Watch(first, TranscriptWatchTarget.Tail);
    Assert.True(tailPage.SetTranscript(tail));
    long prior = (await Read(tailPage, "transcriptSnapshot")).GetProperty("sequence").GetInt64();

    var firstReply = AppendExact(first);
    store.PublishTranscriptProjectionChange(first, 0);
    var firstAttempt = await worker.Entered.Reader.ReadAsync(deadline.Token);
    Assert.Equal(firstReply.EntryId, firstAttempt.Message);
    AssertPending(await Read(tailPage, "transcriptProjection"), prior);

    var otherRun = TranscriptWorkFixture.Begin(store, other);
    Guid otherRequest = TranscriptWorkFixture.StartRequest(store, otherRun);
    Assert.True(store.LlmResponses.Append(otherRun, new(otherRequest, Guid.NewGuid(), 0, "retained reply", false)));
    Assert.True(otherPage.SetTranscript(Watch(other, TranscriptWatchTarget.Tail)));
    var otherSnapshot = await Read(otherPage, "transcriptSnapshot");
    var retained = new TranscriptRetainedBoard(other, 0, otherSnapshot.GetProperty("window").GetProperty("rows")
        .EnumerateArray().Select(row => row.GetProperty("entryOrder").GetInt64()).ToArray());
    Assert.Contains("retained reply", otherSnapshot.GetRawText(), StringComparison.Ordinal);

    var secondReply = AppendExact(second);
    var seek = Watch(second, new("anchor", secondReply, 0)) with { RetainedBoards = [retained] };
    Assert.True(seekPage.SetTranscript(seek));
    AssertPending(await Read(seekPage, "transcriptProjection"), 0);
    Assert.False(worker.Entered.Reader.TryRead(out _), "the second rebuild cannot start while the first is held");

    // There have been no further writes, notices or timer ticks. Completion must wake the tail.
    firstAttempt.Release.SetResult(TranscriptExactRebuildResult.Succeeded);
    var ready = await Read(tailPage, "transcriptDelta");
    Assert.Equal(prior + 1, ready.GetProperty("sequence").GetInt64());
    Assert.Equal(JsonValueKind.Object, ready.GetProperty("window").ValueKind);
    Assert.Equal(JsonValueKind.Object, ready.GetProperty("support").ValueKind);
    var secondAttempt = await worker.Entered.Reader.ReadAsync(deadline.Token);
    Assert.Equal(secondReply.EntryId, secondAttempt.Message);
    publisher.Reconcile();
    await Read(otherPage, "transcriptHeartbeat");

    // A pending handoff must lose its retained board immediately if those durable rows disappear.
    Assert.Equal((true, true), store.LlmResponses.DiscardProvisionalResponse(otherRun, otherRequest));
    store.PublishTranscriptProjectionChange(other, 0, invalidate: true);
    var invalidation = await Read(seekPage, "transcriptInvalidate");
    Assert.Equal(other, Assert.Single(invalidation.GetProperty("invalidatedSessions").EnumerateArray()).GetGuid());
    Assert.Equal(JsonValueKind.Null, invalidation.GetProperty("window").ValueKind);
    secondAttempt.Release.SetResult(TranscriptExactRebuildResult.BudgetExceeded);
    var failure = await Read(seekPage, "transcriptProjection");
    Assert.Equal("budgetExceeded", failure.GetProperty("projection").GetProperty("error").GetString());
    Assert.True(failure.GetProperty("projection").GetProperty("retryable").GetBoolean());
    Assert.Equal(0, failure.GetProperty("sequence").GetInt64());
    Assert.Equal(JsonValueKind.Null, failure.GetProperty("window").ValueKind);

    // Re-registering the same destination (as on reconnect) and reconciling do not repeat the attempt.
    publisher.Reconcile();
    seek = seek with { RequestId = Guid.NewGuid(), RetainedBoards = null };
    Assert.True(seekPage.SetTranscript(seek));
    var stillFailed = await Read(seekPage, "transcriptProjection");
    Assert.Equal(failure.GetProperty("projection").GetRawText(), stillFailed.GetProperty("projection").GetRawText());
    Assert.False(worker.Entered.Reader.TryRead(out _));
    Assert.True(seekPage.SetTranscript(seek with { RequestId = Guid.NewGuid(), RetryExact = true }));
    var retry = await worker.Entered.Reader.ReadAsync(deadline.Token);
    Assert.Equal(secondReply.EntryId, retry.Message);
    AssertPending(await Read(seekPage, "transcriptProjection"), 0);
    retry.Release.SetResult(TranscriptExactRebuildResult.Succeeded);
    var reached = await Read(seekPage, "transcriptSnapshot");
    Assert.Equal(secondReply.EntryId, reached.GetProperty("anchor").GetProperty("entry").GetProperty("entryId").GetGuid());

    SessionEventPage Page() => new(sessions.BootId, _ => { }, transcriptPublisher: publisher);
    TranscriptEntryRef AppendExact(Guid id) {
      var run = TranscriptWorkFixture.Begin(store, id);
      var request = TranscriptWorkFixture.StartRequest(store, run);
      Guid reply = Guid.NewGuid();
      Assert.True(store.LlmResponses.Append(run, new(request, reply, 0, HeldExactWorker.Source, true)));
      return new(run.ExecutionId, reply, TranscriptEntryKind.Text, 0);
    }
    async Task<JsonElement> Read(SessionEventPage page, string name) {
      var next = await page.ReadNextAsync(deadline.Token);
      TranscriptPageFrame item = Assert.IsType<TranscriptPageFrame>(next.Transcript);
      using var json = JsonDocument.Parse(item.Frame.Body);
      if (name != item.Frame.Name)
        Assert.Fail($"Expected {name}; received {item.Frame.Name}: {json.RootElement.GetRawText()}");
      return json.RootElement.Clone();
    }
    static TranscriptWatchRequest Watch(Guid id, TranscriptWatchTarget target) =>
        new(TranscriptWatchRequest.CurrentVersion, id, Guid.NewGuid(), target);
    static void AssertPending(JsonElement frame, long sequence) {
      Assert.Equal(JsonValueKind.Null, frame.GetProperty("projection").GetProperty("error").ValueKind);
      Assert.Equal(JsonValueKind.Null, frame.GetProperty("window").ValueKind);
      Assert.Equal(sequence, frame.GetProperty("sequence").GetInt64());
    }
  }

  private sealed class HeldExactWorker : ITranscriptExactRebuild {
    private static readonly string Definition = "\n\n[shared]: https://example.test/" + new string('x', 2048) + "\n";
    // Keep the late repair over its source/expansion limit without exceeding the final DOM-use limit.
    internal static readonly string Source = string.Concat(Enumerable.Repeat("[a visible example with more label text][shared] ", 400))
        [..(16 * 1024 - Definition.Length)] + Definition;
    internal Channel<Attempt> Entered { get; } = Channel.CreateUnbounded<Attempt>();

    public async Task<TranscriptExactRebuildResult> RunAsync(MessageContentExtent extent, TranscriptMarkdownIdentity identity,
        Action<TranscriptMarkdownBlock, byte[]> acceptUnpublished, CancellationToken cancellation) {
      var release = new TaskCompletionSource<TranscriptExactRebuildResult>(TaskCreationOptions.RunContinuationsAsynchronously);
      Assert.True(Entered.Writer.TryWrite(new(identity.MessageId, release)));
      var result = await release.Task.WaitAsync(cancellation);
      if (result == TranscriptExactRebuildResult.Succeeded) {
        foreach (var block in TranscriptMarkdownFormatter.FormatRebuild(Source, identity, localImages: true, cancellation))
          acceptUnpublished(block, TranscriptMarkdownFormatter.Encode(block));
      }
      return result;
    }

    internal sealed record Attempt(Guid Message, TaskCompletionSource<TranscriptExactRebuildResult> Release);
  }

  [Fact]
  public async Task SlowPageRejectsWholeBatchWithoutEvictingOrdinaryEventsOrReorderingFrames() {
    var queue = new SessionEventQueue();
    Guid id = Guid.NewGuid();
    var small = new TranscriptFrame("transcriptSnapshot", [1]);
    var large = new TranscriptFrame("transcriptDelta", new byte[TranscriptFrame.MaxBytes - TranscriptFrame.RequestEnvelopeBytes]);
    Assert.True(queue.EnqueueTranscript(id, [small]));
    Assert.True(queue.Enqueue(new("status", id, "idle")));
    Assert.False(queue.EnqueueTranscript(id, Enumerable.Repeat(large, 9).ToArray()));
    Assert.False(queue.IsClosed);
    var status = await queue.ReadNextAsync(TimeSpan.Zero, CancellationToken.None);
    var transcript = await queue.ReadNextAsync(TimeSpan.Zero, CancellationToken.None);
    Assert.Equal("status", status.Event?.Name);
    Assert.Same(small, transcript.Transcript?.Frame);
    Assert.True((await queue.ReadNextAsync(TimeSpan.Zero, CancellationToken.None)).Heartbeat);
  }

  [Fact]
  public void RangeRetainsExactEdgesAndReferencesOnlyThePreviousBoardWhenSliding() {
    var a = new TranscriptProjectedBlock("a", 1, TranscriptProjectedKind.User);
    var b = new TranscriptProjectedBlock("b", 2, TranscriptProjectedKind.User);
    var c = new TranscriptProjectedBlock("c", 3, TranscriptProjectedKind.User);
    var d = new TranscriptProjectedBlock("d", 4, TranscriptProjectedKind.User);
    var original = TranscriptViewportUpdate.Versions(Viewport(a, b, c));

    // A reused ID with different placement must carry the new full body.
    var edited = Viewport(a, b with { EntryOrder = 3 }, c);
    var middle = TranscriptViewportUpdate.Replace(edited, TranscriptViewportUpdate.Versions(edited), original);
    Assert.Equal(new(1, 1), middle.ReplaceRange);
    Assert.IsType<TranscriptBlockBody>(Assert.Single(middle.Window.Blocks));
    Assert.Equal(3, middle.Window.BlockCount);

    var slid = Viewport(b, c, d);
    var edge = TranscriptViewportUpdate.Replace(slid, TranscriptViewportUpdate.Versions(slid), original);
    Assert.Equal(new(0, 3), edge.ReplaceRange);
    Assert.Equal(original.Skip(1), edge.Window.Blocks.Take(2));
    Assert.IsType<TranscriptBlockBody>(edge.Window.Blocks[2]);

    static TranscriptViewport Viewport(params TranscriptProjectedBlock[] blocks) => new(TranscriptWatchTarget.Tail, null,
        new(new(Guid.Empty, 0, 0, 0, 0), TranscriptMarkdownFormatter.RepresentationVersion, blocks, [], false, false), null, null);
  }

  [Fact]
  public void SharedReplayExpiresAsAUnitAndNeverCrossesAnEpochOrSession() {
    var journal = new TranscriptReplayJournal(byteLimit: 1024, batchLimit: 2);
    Guid session = Guid.NewGuid(), epoch = Guid.NewGuid();
    var first = new TranscriptFrame("transcriptDelta", [1]);
    var second = new TranscriptFrame("transcriptDelta", [2]);
    var third = new TranscriptFrame("transcriptDelta", [3]);
    var head = new TranscriptFrameCursor(session, epoch, 0, 3);
    journal.Add(head with { Sequence = 1 }, [first]);
    journal.Add(head with { Sequence = 2 }, [second]);
    journal.Add(head, [third]);
    Assert.Null(journal.Replay(head, new(epoch, 0, 0)));
    Assert.Equal([second, third], Assert.IsType<TranscriptFrame[]>(journal.Replay(head, new(epoch, 0, 1))));
    Assert.Null(journal.Replay(head, new(Guid.NewGuid(), 0, 1)));
    Assert.Null(journal.Replay(head with { Session = Guid.NewGuid() }, new(epoch, 0, 1)));
    journal.Remove(session);
    Assert.Null(journal.Replay(head, new(epoch, 0, 2)));
  }
}
