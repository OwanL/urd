using System.Text;
using Microsoft.Data.Sqlite;
using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.MarkdownRendering;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.TranscriptProjection;
using Xunit;

namespace Urd.Backend.Tests.TranscriptProjection;

public sealed class TranscriptProjectionTests {
  [Fact]
  public async Task TailAndDistantAnchorReturnSameBlocksAfterReopenAndCacheLoss() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Guid reply = Guid.NewGuid();
    var source = new StringBuilder();
    for (int i = 0; i < 100; i++) {
      string segment = $"## Segment {i}\n\n{new string('x', 2900)}🙂\n\n";
      source.Append(segment);
      Assert.True(store.LlmResponses.Append(run, new(request, reply, i, segment, i == 99)));
    }

    var anchor = new TranscriptSourceAnchor(new(run.ExecutionId, reply, TranscriptEntryKind.Text, 0), 51_200);
    TranscriptBlockWindow tail, middle;
    await using (var projection = store.OpenTranscriptProjection()) {
      tail = await projection.ReadAsync(session, 0);
      middle = await projection.ReadAsync(session, 0, anchor);
    }
    Assert.True(tail.HasBefore);
    Assert.False(tail.HasAfter);
    Assert.True(middle.HasBefore);
    Assert.True(middle.HasAfter);
    Assert.InRange(tail.Blocks.Count, 1, TranscriptProjectionReader.WindowBlocks);
    Assert.All(middle.Blocks, block => Assert.Equal(reply, block.Markdown!.Identity.MessageId));
    Assert.Contains(middle.Blocks, block => block.Markdown!.Source.Start <= anchor.Utf8Offset
        && block.Markdown.Source.End >= anchor.Utf8Offset);
    int sourceBytes = Encoding.UTF8.GetByteCount(source.ToString());
    Assert.InRange(tail.Blocks[^1].Markdown!.Source.End, sourceBytes - 2, sourceBytes);

    await using (var reopened = store.OpenTranscriptProjection()) {
      Assert.Equal(Fingerprint(tail), Fingerprint(await reopened.ReadAsync(session, 0)));
      Assert.Equal(Fingerprint(middle), Fingerprint(await reopened.ReadAsync(session, 0, anchor)));
    }
    string[] cacheFiles = Directory.GetFiles(Path.GetDirectoryName(database.Path)!, "urd.sqlite.transcript-cache.sqlite*");
    Assert.NotEmpty(cacheFiles);
    foreach (string file in cacheFiles)
      await File.WriteAllTextAsync(file, "not a SQLite cache");
    await using (var damaged = store.OpenTranscriptProjection())
      Assert.Equal(Fingerprint(tail), Fingerprint(await damaged.ReadAsync(session, 0)));
    foreach (string file in Directory.EnumerateFiles(Path.GetDirectoryName(database.Path)!, "urd.sqlite.transcript-cache.sqlite*"))
      File.Delete(file);
    await using var rebuilt = store.OpenTranscriptProjection();
    Assert.Equal(Fingerprint(tail), Fingerprint(await rebuilt.ReadAsync(session, 0)));
  }

  [Fact]
  public async Task OpenTailReadsOnlyCommittedAppendsAndSettlesToTheStoredProjection() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Guid reply = Guid.NewGuid();
    await using var projection = store.OpenTranscriptProjection();

    const string head = "heading\n";
    const string body = "======\n\n```txt\nrow 🙂\n";
    const string tail = "```\n\nLast line";
    Assert.True(store.LlmResponses.Append(run, new(request, reply, 0, head, false)));
    var first = await projection.ReadAsync(session, 0);
    Assert.False(Assert.Single(first.Rows, row => row.Entry.Entry.EntryId == reply).Entry.Text!.IsClosed);
    Assert.True(store.LlmResponses.Append(run, new(request, reply, 1, body, false)));
    var middle = await projection.ReadAsync(session, 0);
    Assert.NotEqual(Fingerprint(first), Fingerprint(middle));
    Assert.True(store.LlmResponses.Append(run, new(request, reply, 2, tail, true)));
    var finished = await projection.ReadAsync(session, 0);
    Assert.True(Assert.Single(finished.Rows, row => row.Entry.Entry.EntryId == reply).Entry.Text!.IsClosed);
    var replyBlocks = finished.Blocks.Select(block => block.Markdown).OfType<TranscriptMarkdownBlock>()
        .Where(block => block.Identity.MessageId == reply).ToArray();
    Assert.NotEmpty(replyBlocks);
    var oracle = TranscriptMarkdownFormatter.Format(head + body + tail, replyBlocks[0].Identity);
    Assert.Equal(oracle.Select(block => block.ContentStamp), replyBlocks.Select(block => block.ContentStamp));
    Assert.Equal(Fingerprint(finished), Fingerprint(await projection.ReadAsync(session, 0)));
  }

  [Fact]
  public async Task LateListLoosenessRevisesLiveAndEarlierCachedSlices() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Guid reply = Guid.NewGuid();
    var segment = string.Concat(Enumerable.Repeat($"- **item** {new string('x', 160)}\r\n", 25));
    const int segments = 24;
    const string suffix = "\r\n- A late loose item\r\n";
    var anchor = new TranscriptSourceAnchor(new(run.ExecutionId, reply, TranscriptEntryKind.Text, 0), 0);
    await using (var projection = store.OpenTranscriptProjection()) {
      for (int i = 0; i < segments; i++)
        Assert.True(store.LlmResponses.Append(run, new(request, reply, i, segment, false)));
      var tight = Lists(await projection.ReadAsync(session, 0));
      Assert.NotEmpty(tight);
      Assert.All(tight, context => Assert.False(context.Flags.HasFlag(TranscriptMarkdownContextState.Loose)));
      Assert.True(store.LlmResponses.Append(run, new(request, reply, segments, suffix, true)));
      var loose = Lists(await projection.ReadAsync(session, 0));
      Assert.NotEmpty(loose);
      Assert.All(loose, context => Assert.True(context.Flags.HasFlag(TranscriptMarkdownContextState.Loose)));
      await WaitForCacheAsync(database.Path, reply, TimeSpan.FromSeconds(10));
    }

    await using var reopened = store.OpenTranscriptProjection((id, _, _) => {
      if (id == reply) throw new InvalidOperationException("The list must be served by the completed cache.");
    });
    var cached = (await reopened.ReadAsync(session, 0, anchor)).Blocks.Select(block => block.Markdown)
        .OfType<TranscriptMarkdownBlock>().Where(block => block.Identity.MessageId == reply).ToArray();
    Assert.NotEmpty(cached);
    var oracle = TranscriptMarkdownFormatter.Format(string.Concat(Enumerable.Repeat(segment, segments)) + suffix,
        cached[0].Identity).Take(cached.Length);
    Assert.Equal(oracle.Select(block => block.ContentStamp), cached.Select(block => block.ContentStamp));

    static TranscriptMarkdownContext[] Lists(TranscriptBlockWindow window) => window.Blocks.Select(block => block.Markdown)
        .OfType<TranscriptMarkdownBlock>().SelectMany(block => block.Contexts)
        .Where(context => context.Kind == MarkdownElementKind.List).ToArray();
  }

  [Fact]
  public async Task LateReferenceReflowSurvivesReopeningTheProjectionCache() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Guid reply = Guid.NewGuid();
    const string use = "[jump][ref]\r\n\r\n";
    string segment = string.Concat(Enumerable.Repeat($"A paragraph {new string('x', 450)} é🌿.\r\n\r\n", 17));
    const int segments = 30;
    string definition = $"[REF]: https://example.test/{new string('u', 25 * 1024)}\r\n";
    var entry = new TranscriptEntryRef(run.ExecutionId, reply, TranscriptEntryKind.Text, 0);
    var anchor = new TranscriptSourceAnchor(entry, 0);
    var distant = new TranscriptSourceAnchor(entry, 15 * Encoding.UTF8.GetByteCount(segment));
    var markdown = use + string.Concat(Enumerable.Repeat(segment, segments)) + definition;
    TranscriptMarkdownBlock[] finished;

    await using (var projection = store.OpenTranscriptProjection()) {
      Assert.True(store.LlmResponses.Append(run, new(request, reply, 0, use, false)));
      for (int i = 1; i <= segments; i++)
        Assert.True(store.LlmResponses.Append(run, new(request, reply, i, segment, false)));
      Assert.NotEmpty(Blocks(await projection.ReadAsync(session, 0)));
      const int firstDefinitionBytes = 14 * 1024;
      Assert.True(store.LlmResponses.Append(run, new(request, reply, segments + 1, definition[..firstDefinitionBytes], false)));
      Assert.True(store.LlmResponses.Append(run, new(request, reply, segments + 2, definition[firstDefinitionBytes..], true)));
      finished = Blocks(await projection.ReadAsync(session, 0));
      Assert.NotEmpty(finished);
      await WaitForCacheAsync(database.Path, reply, TimeSpan.FromSeconds(10));
    }

    var oracle = TranscriptMarkdownFormatter.Format(markdown, finished[0].Identity).ToArray();
    Assert.Equal(oracle.TakeLast(finished.Length).Select(TranscriptMarkdownFormatter.Encode),
        finished.Select(TranscriptMarkdownFormatter.Encode));
    await using var reopened = store.OpenTranscriptProjection((id, _, _) => {
      if (id == reply) throw new InvalidOperationException("Expected a complete repaired cache generation.");
    });
    var head = Blocks(await reopened.ReadAsync(session, 0, anchor));
    Assert.Contains(head, block => block.Contexts.Any(ctx => ctx.Kind == MarkdownElementKind.Link));
    var afterRepair = Blocks(await reopened.ReadAsync(session, 0, distant));
    Assert.NotEmpty(afterRepair);
    Assert.All(afterRepair, block => Assert.Equal(TranscriptMarkdownFormatter.Encode(oracle[block.Order]),
        TranscriptMarkdownFormatter.Encode(block)));

    TranscriptMarkdownBlock[] Blocks(TranscriptBlockWindow window) => window.Blocks.Select(block => block.Markdown)
        .OfType<TranscriptMarkdownBlock>().Where(block => block.Identity.MessageId == reply).ToArray();
  }

  [Fact]
  public async Task ARevisedGiantHeadingSurvivesReopeningTheProjectionCache() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Guid reply = Guid.NewGuid();
    var segment = string.Concat(Enumerable.Repeat("A long paragraph with **emphasis** and Unicode é🌱. ", 140));
    const int segments = 12;
    const string suffix = "final word\r\n======\r\n";
    var anchor = new TranscriptSourceAnchor(new(run.ExecutionId, reply, TranscriptEntryKind.Text, 0), 0);
    await using (var projection = store.OpenTranscriptProjection()) {
      for (int i = 0; i < segments; i++)
        Assert.True(store.LlmResponses.Append(run, new(request, reply, i, segment, false)));
      Assert.NotEmpty(Blocks(await projection.ReadAsync(session, 0)));
      Assert.True(store.LlmResponses.Append(run, new(request, reply, segments, suffix, true)));
      Assert.All(Blocks(await projection.ReadAsync(session, 0)), block =>
          Assert.Equal(MarkdownElementKind.Heading, block.Contexts[0].Kind));
      await WaitForCacheAsync(database.Path, reply, TimeSpan.FromSeconds(10));
    }
    await using var reopened = store.OpenTranscriptProjection((id, _, _) => {
      if (id == reply) throw new InvalidOperationException("The revised message must be served by the completed cache.");
    });
    var cached = Blocks(await reopened.ReadAsync(session, 0, anchor));
    Assert.NotEmpty(cached);
    var oracle = TranscriptMarkdownFormatter.Format(string.Concat(Enumerable.Repeat(segment, segments)) + suffix, cached[0].Identity);
    Assert.Equal(oracle.Take(cached.Length).Select(block => block.ContentStamp), cached.Select(block => block.ContentStamp));

    TranscriptMarkdownBlock[] Blocks(TranscriptBlockWindow window) => window.Blocks.Select(block => block.Markdown)
        .OfType<TranscriptMarkdownBlock>().Where(block => block.Identity.MessageId == reply).ToArray();
  }

  [Fact]
  public async Task ChecksSameRevisionRetractionAndRefusesOldRevisionEvenWithDerivedData() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Guid initial = Guid.NewGuid();
    Assert.True(store.LlmResponses.Append(run, new(request, initial, 0, "first attempt", true)));
    var removed = new TranscriptSourceAnchor(new(run.ExecutionId, initial, TranscriptEntryKind.Text, 0), 0);
    await using var projection = store.OpenTranscriptProjection();
    Assert.Contains((await projection.ReadAsync(session, 0)).Rows, row => row.Entry.Entry == removed.Entry);
    Assert.Equal((true, true), store.LlmResponses.DiscardProvisionalResponse(run, request));
    Guid replacement = Guid.NewGuid();
    Assert.True(store.LlmResponses.Append(run, new(request, replacement, 0, "replacement", true)));
    await Assert.ThrowsAsync<KeyNotFoundException>(() => projection.ReadAsync(session, 0, removed));
    Assert.DoesNotContain((await projection.ReadAsync(session, 0)).Rows, row => row.Entry.Entry == removed.Entry);
    database.ForceHistoryRevision(1);
    await Assert.ThrowsAsync<HistoryRevisionConflictException>(() => projection.ReadAsync(session, 0));
  }

  [Fact]
  public async Task WorkMarkerAndToolLabelsShareOneFlatOrder() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    TranscriptWorkFixture.Append(store, session, 2).Settle(store, workingMs: 123);
    await using var projection = store.OpenTranscriptProjection();
    TranscriptBlockWindow window = await projection.ReadAsync(session, 0);
    TranscriptProjectedBlock marker = Assert.Single(window.Blocks, block => block.Kind == TranscriptProjectedKind.WorkedFor);
    Assert.Equal(123, Assert.Single(window.Rows, row => row.EntryOrder == marker.EntryOrder).Fold!.WorkingMs);
    Assert.Equal(2, window.Blocks.Count(block => block.Kind == TranscriptProjectedKind.Tool));
    Assert.All(window.Rows.Where(row => row.Entry.Tool is not null), row => Assert.Equal("fake", row.ToolLabel!.Title));
    Assert.Equal(window.Blocks.Select(block => block.EntryOrder).Order(), window.Blocks.Select(block => block.EntryOrder));
  }

  [Fact]
  public async Task SubagentTitleAndModelAreResolvedWithTheOwningToolRow() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    Guid parent = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, parent);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Assert.True(store.LlmResponses.RecordToolCall(run, request, "delegate", "subagent"));
    Guid child = store.Sessions.CreateSubagent(Guid.NewGuid(), parent, "delegate", owningRequestId: request).Id;
    var childRun = TranscriptWorkFixture.Begin(store, child);
    Assert.True(store.Prepass.TryClaimTitle(childRun));

    await using var projection = store.OpenTranscriptProjection();
    var unnamed = Assert.Single((await projection.ReadAsync(parent, 0)).Rows, row => row.Child is not null);
    Assert.Equal(child, unnamed.Child!.SessionId);
    Assert.Equal(TestLlmSelection.Default.ModelId, unnamed.Child.ModelId);
    Assert.Null(unnamed.Child.Title);
    Assert.StartsWith("Subagent ", unnamed.ToolLabel!.Title, StringComparison.Ordinal);

    Assert.Equal("Transcript audit", store.Prepass.PublishTitle(childRun, "Transcript audit"));
    var named = Assert.Single((await projection.ReadAsync(parent, 0)).Rows, row => row.Child is not null);
    Assert.Equal("Transcript audit", named.ToolLabel!.Title);
    Assert.Equal(unnamed.Entry.Entry, named.Entry.Entry);
  }

  [Fact]
  public async Task ColdFormattingDoesNotBlockAnotherEntryOrCachedAndEmptyViews() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    var first = AddReply(store, "parked first reply");
    var second = AddReply(store, "parked second reply");
    var cold = AddReply(store, "independent cold reply");
    var warm = AddReply(store, "cached reply");
    Guid empty = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    using var release = new ManualResetEventSlim();
    using var cancelFirst = new CancellationTokenSource();
    var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var firstCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    await using var projection = store.OpenTranscriptProjection((id, completeCache, cancellation) => {
      if (completeCache)
        return;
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
      }
    });

    TimeSpan deadline = TimeSpan.FromSeconds(10);
    var expected = await projection.ReadAsync(warm.Session, 0).WaitAsync(deadline);
    await WaitForCacheAsync(database.Path, warm.Reply, deadline);
    var uncachedRequest = new TranscriptSourceAnchor(expected.Rows.Single(row => row.Entry.Entry.EntryId == warm.Reply).Entry.Entry, 1);
    Task<TranscriptBlockWindow> heldFirst = projection.ReadAsync(first.Session, 0, cancellation: cancelFirst.Token);
    Task<TranscriptBlockWindow>? heldSecond = null;
    try {
      await firstStarted.Task.WaitAsync(deadline);
      Assert.Contains((await projection.ReadAsync(cold.Session, 0).WaitAsync(deadline)).Blocks,
          block => block.Markdown?.Identity.MessageId == cold.Reply);
      heldSecond = projection.ReadAsync(second.Session, 0);
      await secondStarted.Task.WaitAsync(deadline);
      Assert.Equal(Fingerprint(expected), Fingerprint(await projection.ReadAsync(warm.Session, 0).WaitAsync(deadline)));
      var fromDisk = await projection.ReadAsync(warm.Session, 0, uncachedRequest).WaitAsync(deadline);
      Assert.Contains(fromDisk.Blocks, block => block.Markdown?.Identity.MessageId == warm.Reply);
      Assert.Empty((await projection.ReadAsync(empty, 0).WaitAsync(deadline)).Blocks);
      await cancelFirst.CancelAsync();
      await Assert.ThrowsAnyAsync<OperationCanceledException>(() => heldFirst.WaitAsync(deadline));
      await firstCanceled.Task.WaitAsync(deadline);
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
    }, background: false, cancelFirst.Token);
    try {
      await started.Task.WaitAsync(deadline);
      var peer = scheduler.RunAsync(request, _ => throw new InvalidOperationException("The peer must join the build."),
          background: false, CancellationToken.None);
      await cancelFirst.CancelAsync();
      await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(deadline));
      release.Set();
      Assert.Same(expected, await peer.WaitAsync(deadline));
    } finally {
      release.Set();
    }
  }

  [Fact]
  public async Task CompleteCacheWarmDoesNotStartBetweenViewportRows() {
    await using var scheduler = new TranscriptFormatScheduler();
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var cacheStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var request = new TranscriptFormatRequest(1, 1, true, true, null, 24);
    var expected = new TranscriptMessagePage([], false, false);
    var deadline = TimeSpan.FromSeconds(10);
    try {
      using (scheduler.PrioritizeViewport()) {
        scheduler.TryWarm(request with { CompleteCache = true }, _ => {
          cacheStarted.TrySetResult();
          release.Task.WaitAsync(deadline, CancellationToken.None).GetAwaiter().GetResult();
          return expected;
        });
        // The jobs share an entry and cannot run concurrently. If the hint starts
        // first, it occupies the entry until released, so this read would time out.
        var visible = scheduler.RunAsync(request, _ => expected, background: false, CancellationToken.None);
        Assert.Same(expected, await visible.WaitAsync(deadline));
        Assert.False(cacheStarted.Task.IsCompleted);
      }
      await cacheStarted.Task.WaitAsync(deadline);
    } finally {
      release.TrySetResult();
    }
  }

  [Fact]
  public async Task RequestedExactRebuildWaitsForTheBackgroundLaneAndPrecedesSpeculation() {
    await using var scheduler = new TranscriptFormatScheduler();
    using var releaseViewport = new ManualResetEventSlim();
    using var releaseRebuild = new ManualResetEventSlim();
    var rebuildStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var warmStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var request = new TranscriptFormatRequest(1, 1, true, true, null, 24);
    var expected = new TranscriptMessagePage([], false, false);
    var deadline = TimeSpan.FromSeconds(10);
    try {
      var first = scheduler.RunAsync(request, cancellation => {
        releaseViewport.Wait(cancellation);
        return expected;
      }, background: false, CancellationToken.None);
      scheduler.TryWarm(request with { EntryOrder = 2 }, _ => {
        warmStarted.TrySetResult();
        return expected;
      });
      var rebuild = scheduler.RunAsync(request with { EntryOrder = 3, RebuildSettlement = true }, cancellation => {
        rebuildStarted.TrySetResult();
        releaseRebuild.Wait(cancellation);
        return expected;
      }, background: false, CancellationToken.None);
      var next = scheduler.RunAsync(request with { EntryOrder = 4 }, _ => expected, background: false, CancellationToken.None);
      Assert.Same(expected, await next.WaitAsync(deadline));
      Assert.False(rebuildStarted.Task.IsCompleted);
      releaseViewport.Set();
      Assert.Same(expected, await first.WaitAsync(deadline));
      await rebuildStarted.Task.WaitAsync(deadline);
      Assert.False(warmStarted.Task.IsCompleted);
      var concurrent = scheduler.RunAsync(request with { EntryOrder = 5 }, _ => expected, background: false, CancellationToken.None);
      Assert.Same(expected, await concurrent.WaitAsync(deadline));
      releaseRebuild.Set();
      Assert.Same(expected, await rebuild.WaitAsync(deadline));
      await warmStarted.Task.WaitAsync(deadline);
    } finally {
      releaseViewport.Set();
      releaseRebuild.Set();
    }
  }

  [Fact]
  public async Task FirstViewportIsUsableWhileItsCompleteCacheBuildIsParked() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Guid reply = Guid.NewGuid();
    for (int index = 0; index < 80; index++) {
      string segment = $"## Checkpoint {index}\n\n{new string('x', 2900)}\n\n";
      Assert.True(store.LlmResponses.Append(run, new(request, reply, index, segment, index == 79)));
    }

    var cacheStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var release = new ManualResetEventSlim();
    await using var projection = store.OpenTranscriptProjection((id, completeCache, cancellation) => {
      if (id == reply && completeCache) {
        cacheStarted.TrySetResult();
        release.Wait(cancellation);
      }
    });
    TimeSpan deadline = TimeSpan.FromSeconds(10);
    var anchor = new TranscriptSourceAnchor(new(run.ExecutionId, reply, TranscriptEntryKind.Text, 0), 16_384);
    try {
      Task<TranscriptBlockWindow> reading = projection.ReadAsync(session, 0, anchor);
      await cacheStarted.Task.WaitAsync(deadline);
      TranscriptBlockWindow window = await reading.WaitAsync(deadline);
      Assert.True(window.HasBefore && window.HasAfter);
      Assert.Contains(window.Blocks, block => block.Markdown?.Source.Start <= anchor.Utf8Offset &&
          block.Markdown.Source.End >= anchor.Utf8Offset);
      Assert.Equal(Fingerprint(window), Fingerprint(await projection.ReadAsync(session, 0, anchor).WaitAsync(deadline)));
    } finally {
      release.Set();
    }
  }

  private static async Task WaitForCacheAsync(string databasePath, Guid reply, TimeSpan timeout) {
    var path = $"{databasePath}.transcript-cache.sqlite.v{TranscriptMarkdownFormatter.RepresentationVersion}";
    using var deadline = new CancellationTokenSource(timeout);
    await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
      DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
    }.ToString());
    await connection.OpenAsync(deadline.Token);
    await using var query = connection.CreateCommand();
    query.CommandText = "SELECT 1 FROM sources WHERE entry=$reply AND complete=1";
    query.Parameters.AddWithValue("$reply", reply.ToString("D"));
    while (await query.ExecuteScalarAsync(deadline.Token) is null)
      await Task.Delay(TimeSpan.FromMilliseconds(15), deadline.Token);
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
