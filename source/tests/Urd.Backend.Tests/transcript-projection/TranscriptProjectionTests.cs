using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.MarkdownRendering;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.Tools;
using Urd.Core.TranscriptProjection;
using Xunit;

namespace Urd.Backend.Tests.TranscriptProjection;

public sealed class TranscriptProjectionTests {
  [Fact]
  public async Task TailAndDistantAnchorReturnSameBlocksAfterReopenAndCacheLoss() {
    using var database = new TemporaryDatabase();
    using var store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Guid reply = Guid.NewGuid();
    string[] batches = Enumerable.Range(0, 100).Select(i => $"## Segment {i}\n\n{new string('x', 2900)}🙂\n\n")
        .Chunk(5).Select(parts => string.Concat(parts)).ToArray();
    string source = string.Concat(batches);
    for (int i = 0; i < batches.Length; i++)
      Assert.True(store.LlmResponses.Append(run, new(request, reply, i, batches[i], i == batches.Length - 1)));

    var anchor = new TranscriptSourceAnchor(new(run.ExecutionId, reply, TranscriptEntryKind.Text, 0), 51_200);
    TranscriptBlockWindow tail, middle;
    await using (var projection = TranscriptProjectionReader.Open(store)) {
      Assert.Throws<InvalidOperationException>(() => TranscriptProjectionReader.Open(store));
      tail = await Read(projection, session);
      middle = await Read(projection, session, anchor);
    }
    Assert.True(tail.HasBefore);
    Assert.False(tail.HasAfter);
    Assert.True(middle.HasBefore);
    Assert.True(middle.HasAfter);
    Assert.InRange(tail.Blocks.Count, 1, TranscriptProjectionReader.WindowBlocks);
    Assert.All(middle.Blocks, block => Assert.Equal(reply, block.Markdown!.Identity.MessageId));
    Assert.Contains(middle.Blocks, block => block.Markdown!.Source.Start <= anchor.Utf8Offset
        && block.Markdown.Source.End >= anchor.Utf8Offset);
    int sourceBytes = Encoding.UTF8.GetByteCount(source);
    Assert.InRange(tail.Blocks[^1].Markdown!.Source.End, sourceBytes - 2, sourceBytes);

    await using (var reopened = TranscriptProjectionReader.Open(store)) {
      Assert.Equal(Fingerprint(tail), Fingerprint(await Read(reopened, session)));
      Assert.Equal(Fingerprint(middle), Fingerprint(await Read(reopened, session, anchor)));
    }
    string[] cacheFiles = Directory.GetFiles(Path.GetDirectoryName(database.Path)!, "urd.sqlite.transcript-cache.sqlite*");
    Assert.NotEmpty(cacheFiles);
    foreach (string file in cacheFiles)
      await File.WriteAllTextAsync(file, "not a SQLite cache");
    await using (var damaged = TranscriptProjectionReader.Open(store))
      Assert.Equal(Fingerprint(tail), Fingerprint(await Read(damaged, session)));
    foreach (string file in Directory.EnumerateFiles(Path.GetDirectoryName(database.Path)!, "urd.sqlite.transcript-cache.sqlite*"))
      File.Delete(file);
    await using var rebuilt = TranscriptProjectionReader.Open(store);
    Assert.Equal(Fingerprint(tail), Fingerprint(await Read(rebuilt, session)));
  }

  [Fact]
  public async Task OpenTailReadsOnlyCommittedAppendsAndSettlesToTheStoredProjection() {
    using var database = new TemporaryDatabase();
    using var store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Guid reply = Guid.NewGuid();
    await using var projection = TranscriptProjectionReader.Open(store);

    const string head = "heading\n";
    const string body = "======\n\n```txt\nrow 🙂\n";
    const string tail = "```\n\nLast line";
    Assert.True(store.LlmResponses.Append(run, new(request, reply, 0, head, false)));
    var first = await Read(projection, session);
    Assert.False(Assert.Single(first.Rows, row => row.Entry.Entry.EntryId == reply).Entry.Text!.IsClosed);
    Assert.True(store.LlmResponses.Append(run, new(request, reply, 1, body, false)));
    var middle = await Read(projection, session);
    Assert.NotEqual(Fingerprint(first), Fingerprint(middle));
    Assert.True(store.LlmResponses.Append(run, new(request, reply, 2, tail, true)));
    var finished = await Read(projection, session);
    Assert.True(Assert.Single(finished.Rows, row => row.Entry.Entry.EntryId == reply).Entry.Text!.IsClosed);
    var replyBlocks = finished.Blocks.Select(block => block.Markdown).OfType<TranscriptMarkdownBlock>()
        .Where(block => block.Identity.MessageId == reply).ToArray();
    Assert.NotEmpty(replyBlocks);
    var oracle = TranscriptMarkdownFormatter.Format(head + body + tail, replyBlocks[0].Identity, localImages: true, default);
    Assert.Equal(oracle.Select(block => block.ContentStamp), replyBlocks.Select(block => block.ContentStamp));
    Assert.Equal(Fingerprint(finished), Fingerprint(await Read(projection, session)));
  }

  [Fact]
  public async Task LateListLoosenessRevisesLiveAndEarlierCachedSlices() {
    using var database = new TemporaryDatabase();
    using var store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Guid reply = Guid.NewGuid();
    var segment = string.Concat(Enumerable.Repeat($"- **item** {new string('x', 160)}\r\n", 25));
    const int segments = 24;
    const string suffix = "\r\n- A late loose item\r\n";
    var anchor = new TranscriptSourceAnchor(new(run.ExecutionId, reply, TranscriptEntryKind.Text, 0), 0);
    await using (var projection = TranscriptProjectionReader.Open(store)) {
      for (int i = 0; i < segments / 3; i++)
        Assert.True(store.LlmResponses.Append(run, new(request, reply, i, string.Concat(Enumerable.Repeat(segment, 3)), false)));
      var tight = Lists(await Read(projection, session));
      Assert.NotEmpty(tight);
      Assert.All(tight, context => Assert.False(context.Flags.HasFlag(TranscriptMarkdownContextState.Loose)));
      Assert.True(store.LlmResponses.Append(run, new(request, reply, segments / 3, suffix, true)));
      var loose = Lists(await Read(projection, session));
      Assert.NotEmpty(loose);
      Assert.All(loose, context => Assert.True(context.Flags.HasFlag(TranscriptMarkdownContextState.Loose)));
      await WaitForCacheAsync(database.Path, reply, TimeSpan.FromSeconds(10));
    }

    await using var reopened = TranscriptProjectionReader.Open(store, (id, _, _) => {
      if (id == reply) throw new InvalidOperationException("The list must be served by the completed cache.");
    });
    var cached = (await Read(reopened, session, anchor)).Blocks.Select(block => block.Markdown)
        .OfType<TranscriptMarkdownBlock>().Where(block => block.Identity.MessageId == reply).ToArray();
    Assert.NotEmpty(cached);
    var oracle = TranscriptMarkdownFormatter.Format(string.Concat(Enumerable.Repeat(segment, segments)) + suffix,
        cached[0].Identity, localImages: true, default).Take(cached.Length);
    Assert.Equal(oracle.Select(block => block.ContentStamp), cached.Select(block => block.ContentStamp));

    static TranscriptMarkdownContext[] Lists(TranscriptBlockWindow window) => window.Blocks.Select(block => block.Markdown)
        .OfType<TranscriptMarkdownBlock>().SelectMany(block => block.Contexts)
        .Where(context => context.Kind == MarkdownElementKind.List).ToArray();
  }

  [Fact]
  public async Task ChecksSameRevisionRetractionAndRefusesOldRevisionEvenWithDerivedData() {
    using var database = new TemporaryDatabase();
    using var store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Guid initial = Guid.NewGuid();
    Assert.True(store.LlmResponses.Append(run, new(request, initial, 0, "first attempt", true)));
    var removed = new TranscriptSourceAnchor(new(run.ExecutionId, initial, TranscriptEntryKind.Text, 0), 0);
    await using var projection = TranscriptProjectionReader.Open(store);
    Assert.Contains((await Read(projection, session)).Rows, row => row.Entry.Entry == removed.Entry);
    Assert.Equal((true, true), store.LlmResponses.DiscardProvisionalResponse(run, request));
    Guid replacement = Guid.NewGuid();
    Assert.True(store.LlmResponses.Append(run, new(request, replacement, 0, "replacement", true)));
    await Assert.ThrowsAsync<KeyNotFoundException>(() => Read(projection, session, removed));
    Assert.DoesNotContain((await Read(projection, session)).Rows, row => row.Entry.Entry == removed.Entry);
    database.ForceHistoryRevision(1);
    await Assert.ThrowsAsync<HistoryRevisionConflictException>(() => Read(projection, session));
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task ACommitRetractingParkedFormatCannotPublishOldBlocks(bool edit) {
    using var database = new TemporaryDatabase();
    using var store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run), reply = Guid.NewGuid();
    Assert.True(store.LlmResponses.Append(run, new(request, reply, 0, "discarded answer", true)));
    var user = Assert.Single(store.History.Read(session, new(TranscriptHistoryMode.Latest, 0)).Entries,
        entry => entry.Entry.Kind == TranscriptEntryKind.User).Text!.From.Message;
    if (edit) {
      Assert.True(store.LlmResponses.CompleteRequest(run, new(request, ExecutionOutcome.Completed)));
      Assert.NotNull(store.SessionExecutions.TryFinish(session, run.ExecutionId, ExecutionOutcome.Completed, canStartQueuedInput: false).Result);
    }

    using var release = new ManualResetEventSlim();
    var started = TestAsync.Signal();
    await using var projection = TranscriptProjectionReader.Open(store, (id, _, cancellation) => {
      if (id == reply) {
        started.TrySetResult();
        release.Wait(cancellation);
      }
    });
    var read = Read(projection, session);
    long revision = 0;
    try {
      await started.Task.WaitAsync(TestAsync.TestTimeout);
      if (edit) {
        var receipt = store.MessageEdits.Replace(session, new(Guid.NewGuid(), user, "replacement", TestLlmSelection.Default));
        revision = receipt.HistoryRevision;
        Assert.Equal(1, revision);
        TranscriptWorkFixture.StartRequest(store, new(session, receipt.ExecutionId, revision));
      } else {
        Assert.Equal((true, true), store.LlmResponses.DiscardProvisionalResponse(run, request));
        Assert.True(store.LlmResponses.Append(run, new(request, reply, 0, "replacement", true)));
      }
    } finally {
      release.Set();
    }
    await Assert.ThrowsAsync<InvalidOperationException>(() => read.WaitAsync(TestAsync.TestTimeout));
    var current = await Read(projection, session, revision: revision);
    var text = current.Blocks.SelectMany(block => block.Markdown?.Text ?? []).Select(value => value.Text).ToArray();
    Assert.Contains("replacement", text);
    Assert.DoesNotContain("discarded answer", text);
  }

  [Fact]
  public async Task RetractionSweepsDiskWhileLargeFormattingIsParked() {
    using var database = new TemporaryDatabase();
    using var store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run), reply = Guid.NewGuid();
    Assert.True(store.LlmResponses.Append(run, new(request, reply, 0, "discarded answer", true)));

    Guid largeSession = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var largeRun = TranscriptWorkFixture.Begin(store, largeSession);
    Guid largeRequest = TranscriptWorkFixture.StartRequest(store, largeRun), largeReply = Guid.NewGuid();
    for (int index = 0; index < 3; index++)
      Assert.True(store.LlmResponses.Append(largeRun, new(largeRequest, largeReply, index, new string('x', 15_000), index == 2)));

    using var release = new ManualResetEventSlim();
    var started = TestAsync.Signal();
    await using var projection = TranscriptProjectionReader.Open(store, (id, background, cancellation) => {
      if (id == largeReply && background) {
        started.TrySetResult();
        release.Wait(cancellation);
      }
    });
    await Read(projection, session);
    await WaitForCacheAsync(database.Path, reply, TestAsync.TestTimeout);
    try {
      Assert.IsType<TranscriptWindowResult.Deferred>(await projection.ReadWindowAsync(largeSession, 0,
          new(TranscriptProjectionTargetKind.Tail), new(new HashSet<Guid>()), TranscriptProjectionReader.WindowBlocks, CancellationToken.None));
      await started.Task.WaitAsync(TestAsync.TestTimeout);
      Assert.Equal((true, true), store.LlmResponses.DiscardProvisionalResponse(run, request));
      await WaitForCacheAsync(database.Path, reply, TestAsync.TestTimeout, present: false);
      Assert.DoesNotContain((await Read(projection, session)).Rows, row => row.Entry.Entry.EntryId == reply);
    } finally {
      release.Set();
    }
  }

  [Fact]
  public async Task ProjectedReadLabelsResolvePathsOnStartAndReturnedRows() {
    using var database = new TemporaryDatabase();
    string workingDirectory = Path.Combine(Path.GetTempPath(), "urd-projected-read-labels");
    using var store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid(), workingDirectory).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    const string callId = "read-call";
    Guid reply = Guid.NewGuid();
    Assert.True(store.LlmResponses.Append(run, new(request, reply, 0, "Reading file", true)));
    Assert.True(store.LlmResponses.CompleteRequest(run, new(request, ExecutionOutcome.Completed, ToolCalls: [
      new(callId, "read", JsonSerializer.SerializeToElement(new { path = "src/Transcript.cs" }))
    ])));
    Assert.True(store.Tools.TryStart(run, request, callId, background: true));
    Assert.True(store.Tools.Complete(run, request,
        new(callId, ExecutionOutcome.Completed, new ToolOutput("file contents", []))));
    TranscriptWorkFixture.StartRequest(store, run);

    await using var projection = TranscriptProjectionReader.Open(store);
    var rows = (await Read(projection, session, open: [run.ExecutionId])).Rows
        .Where(row => row.Entry.Tool?.RequestId == request).ToArray();
    Assert.Collection(rows,
        row => Assert.Equal(TranscriptEntryKind.Tool, row.Entry.Entry.Kind),
        row => Assert.Equal(TranscriptEntryKind.ToolCompletion, row.Entry.Entry.Kind));
    string expectedPath = Path.GetFullPath(Path.Combine(workingDirectory, "src/Transcript.cs"));
    foreach (var row in rows) {
      Assert.Equal("Transcript.cs", row.ToolLabel!.Title);
      Assert.Equal(expectedPath, row.ToolLabel.Path);
    }
  }

  [Theory]
  [InlineData("Approve", ExecutionOutcome.Completed, false, "Approve")]
  [InlineData("Approve", ExecutionOutcome.Completed, true, "Approve")]
  [InlineData("approve", ExecutionOutcome.Completed, false, null)]
  [InlineData("Approve ", ExecutionOutcome.Completed, false, null)]
  [InlineData("Private reply", ExecutionOutcome.Completed, false, null)]
  [InlineData("Approve", ExecutionOutcome.Failed, false, null)]
  [InlineData("Approve", ExecutionOutcome.Cancelled, false, null)]
  public async Task QuestionLabelShowsOnlyAnExactChoiceOnTheAnswerRow(
      string answer, ExecutionOutcome outcome, bool background, string? expected) {
    using var database = new TemporaryDatabase();
    using var store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Assert.True(store.LlmResponses.Append(run, new(request, Guid.NewGuid(), 0, "", true)));
    var arguments = JsonSerializer.SerializeToElement(new {
      question = "Continue?", context = new string('x', 5000), choices = new[] { new string('y', 500), "Approve" }
    });
    Assert.True(store.LlmResponses.CompleteRequest(run, new(request, ExecutionOutcome.Completed, ToolCalls: [
      new("question", "ask_user", arguments)
    ])));
    Assert.True(store.Tools.TryStart(run, request, "question", background));
    await using var projection = TranscriptProjectionReader.Open(store);
    var pending = Assert.Single((await Read(projection, session)).Rows, row => row.Entry.Tool is not null);
    Assert.Equal("Question", pending.ToolLabel!.Title);
    Assert.Null(pending.ToolLabel.Detail);

    Assert.True(store.Tools.Complete(run, request, new("question", outcome, new ToolOutput(answer, []))));
    if (background)
      TranscriptWorkFixture.StartRequest(store, run);
    var rows = (await Read(projection, session)).Rows.Where(row => row.Entry.Tool is not null).ToArray();
    Assert.Equal(background ? 2 : 1, rows.Length);
    if (background)
      Assert.Null(rows[0].ToolLabel!.Detail);
    Assert.Equal(expected is null ? "Question" : "You chose", rows[^1].ToolLabel!.Title);
    Assert.Equal(expected, rows[^1].ToolLabel!.Detail);
  }

  [Fact]
  public async Task WorkMarkerAndToolLabelsShareOneFlatOrder() {
    using var database = new TemporaryDatabase();
    using var store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var turn = TranscriptWorkFixture.Append(store, session, 2);
    turn.Settle(store, workingMs: 123);
    await using var projection = TranscriptProjectionReader.Open(store);
    TranscriptBlockWindow window = await Read(projection, session, open: [turn.Run.ExecutionId]);
    TranscriptBlock marker = Assert.Single(window.Blocks, block => block.Kind == TranscriptBlockKind.WorkedFor);
    Assert.Equal(123, Assert.Single(window.Rows, row => row.EntryOrder == marker.EntryOrder).Fold!.WorkingMs);
    Assert.Equal(2, window.Blocks.Count(block => block.Kind == TranscriptBlockKind.Tool));
    Assert.All(window.Rows.Where(row => row.Entry.Tool is not null), row => Assert.Equal("fake", row.ToolLabel!.Title));
    Assert.Equal(window.Blocks.Select(block => block.EntryOrder).Order(), window.Blocks.Select(block => block.EntryOrder));
  }

  [Fact]
  public async Task SubagentTitleAndModelAreResolvedWithTheOwningToolRow() {
    using var database = new TemporaryDatabase();
    using var store = TestStore.Open(database);
    Guid parent = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, parent);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Assert.True(store.LlmResponses.RecordToolCall(run, request, "delegate", "subagent"));
    Guid child = store.Sessions.CreateSubagent(Guid.NewGuid(), parent, "delegate", owningRequestId: request).Id;
    var childRun = TranscriptWorkFixture.Begin(store, child);
    Assert.True(store.Prepass.TryClaimTitle(childRun));

    await using var projection = TranscriptProjectionReader.Open(store);
    var unnamed = Assert.Single((await Read(projection, parent)).Rows, row => row.Child is not null);
    Assert.Equal(child, unnamed.Child!.SessionId);
    Assert.Equal(TestLlmSelection.Default.ModelId, unnamed.Child.ModelId);
    Assert.Null(unnamed.Child.Title);
    Assert.StartsWith("Subagent ", unnamed.ToolLabel!.Title, StringComparison.Ordinal);

    Assert.Equal("Transcript audit", store.Prepass.PublishTitle(childRun, "Transcript audit"));
    var named = Assert.Single((await Read(projection, parent)).Rows, row => row.Child is not null);
    Assert.Equal("Transcript audit", named.ToolLabel!.Title);
    Assert.Equal(unnamed.Entry.Entry, named.Entry.Entry);
  }

  [Fact]
  public async Task ColdFormattingDoesNotBlockAnotherEntryOrCachedAndEmptyViews() {
    using var database = new TemporaryDatabase();
    using var store = TestStore.Open(database);
    var first = AddReply(store, "parked first reply");
    var second = AddReply(store, "parked second reply");
    var cold = AddReply(store, "independent cold reply");
    var warm = AddReply(store, "cached reply");
    Guid empty = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    TimeSpan deadline = TestAsync.TestTimeout;
    TranscriptBlockWindow expected;
    // Reopen after draining cache writes so only the disk page can serve the new anchor.
    await using (var seed = TranscriptProjectionReader.Open(store))
      expected = await Read(seed, warm.Session).WaitAsync(deadline);
    var anchor = new TranscriptSourceAnchor(expected.Rows.Single(row => row.Entry.Entry.EntryId == warm.Reply).Entry.Entry, 1);

    using var release = new ManualResetEventSlim();
    using var cancelFirst = new CancellationTokenSource();
    var firstStarted = TestAsync.Signal();
    var secondStarted = TestAsync.Signal();
    var firstCanceled = TestAsync.Signal();
    int coldFormats = 0;
    await using var projection = TranscriptProjectionReader.Open(store, (id, _, cancellation) => {
      if (id == first.Reply) {
        firstStarted.TrySetResult();
        try {
          release.Wait(cancellation);
        } finally {
          if (cancellation.IsCancellationRequested)
            firstCanceled.TrySetResult();
        }
      } else if (id == second.Reply) {
        secondStarted.TrySetResult();
        release.Wait(cancellation);
      } else if (id == cold.Reply) {
        Interlocked.Increment(ref coldFormats);
      }
    });

    Task<TranscriptBlockWindow> heldFirst = Read(projection, first.Session, cancellation: cancelFirst.Token);
    Task<TranscriptBlockWindow>? heldSecond = null;
    try {
      await firstStarted.Task.WaitAsync(deadline);
      heldSecond = Read(projection, second.Session);
      await secondStarted.Task.WaitAsync(deadline);
      var fromDisk = await Read(projection, warm.Session, anchor).WaitAsync(deadline);
      Assert.Equal(Fingerprint(expected), Fingerprint(fromDisk));
      Assert.Empty((await Read(projection, empty).WaitAsync(deadline)).Blocks);
      await cancelFirst.CancelAsync();
      await Assert.ThrowsAnyAsync<OperationCanceledException>(() => heldFirst.WaitAsync(deadline));
      await firstCanceled.Task.WaitAsync(deadline);

      var formatted = await Read(projection, cold.Session).WaitAsync(deadline);
      Assert.Contains(formatted.Blocks, block => block.Markdown?.Identity.MessageId == cold.Reply);
      Assert.Equal(Fingerprint(formatted), Fingerprint(await Read(projection, cold.Session).WaitAsync(deadline)));
      Assert.Equal(1, Volatile.Read(ref coldFormats));
    } finally {
      release.Set();
      if (heldSecond is not null)
        await heldSecond.WaitAsync(deadline);
    }
  }

  [Fact]
  public async Task CancelingOneReaderDoesNotCancelASharedViewportBuild() {
    await using var scheduler = new TranscriptFormatScheduler();
    using var cancelFirst = new CancellationTokenSource();
    using var release = new ManualResetEventSlim();
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var request = new TranscriptFormatRequest(1, 1, true, true, null, 24);
    var expected = new TranscriptMessagePage([], false, false);
    var deadline = TimeSpan.FromSeconds(10);
    var first = scheduler.RunAsync(request, cancellation => {
      started.TrySetResult();
      release.Wait(cancellation);
      return expected;
    }, cancelFirst.Token);
    try {
      await started.Task.WaitAsync(deadline);
      var peer = scheduler.RunAsync(request, _ => throw new InvalidOperationException("The peer must join the build."),
          CancellationToken.None);
      await cancelFirst.CancelAsync();
      await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(deadline));
      release.Set();
      Assert.Same(expected, await peer.WaitAsync(deadline));
    } finally {
      release.Set();
    }
  }

  private static async Task<TranscriptBlockWindow> Read(TranscriptProjectionReader reader, Guid session,
      TranscriptSourceAnchor? anchor = null, HashSet<Guid>? open = null, long revision = 0, CancellationToken cancellation = default) {
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
    deadline.CancelAfter(TimeSpan.FromSeconds(15));
    var target = anchor is null ? new TranscriptProjectionTarget(TranscriptProjectionTargetKind.Tail)
        : new TranscriptProjectionTarget(TranscriptProjectionTargetKind.Anchor, anchor);
    while (true) {
      var result = await reader.ReadWindowAsync(session, revision, target, new(open ?? []),
          TranscriptProjectionReader.WindowBlocks, deadline.Token);
      if (result is TranscriptWindowResult.Ready ready)
        return ready.Window;
      Assert.IsType<TranscriptWindowResult.Deferred>(result);
      await Task.Delay(15, deadline.Token);
    }
  }

  private static async Task WaitForCacheAsync(string databasePath, Guid reply, TimeSpan timeout, bool present = true) {
    var path = $"{databasePath}.transcript-cache.sqlite.simple.v{TranscriptProjectionReader.FormatterVersion}";
    using var deadline = new CancellationTokenSource(timeout);
    await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
      DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
    }.ToString());
    await connection.OpenAsync(deadline.Token);
    await using var query = connection.CreateCommand();
    query.CommandText = "SELECT 1 FROM sources WHERE entry=$reply AND complete=1";
    query.Parameters.AddWithValue("$reply", reply.ToString("D"));
    while (await IsCachedAsync() != present)
      await Task.Delay(TimeSpan.FromMilliseconds(15), deadline.Token);

    async Task<bool?> IsCachedAsync() {
      const int sqliteBusy = 5;
      try {
        return await query.ExecuteScalarAsync(deadline.Token) is not null;
      } catch (SqliteException error) when (error.SqliteErrorCode == sqliteBusy) {
        // A writer can hold the lock through one poll. Busy proves neither presence nor removal.
        return null;
      }
    }
  }

  private static (Guid Session, Guid Reply) AddReply(UrdStore store, string source) {
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Guid reply = Guid.NewGuid();
    Assert.True(store.LlmResponses.Append(run, new(request, reply, 0, source, true)));
    return (session, reply);
  }

  private static string[] Fingerprint(TranscriptBlockWindow window) => window.Blocks.Select(block =>
      block.Id + ":" + block.Markdown?.ContentStamp).ToArray();
}
