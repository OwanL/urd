using System.Diagnostics;
using System.Text;
using Microsoft.Data.Sqlite;
using Urd.Backend.Tests.Support;
using Urd.Core.MarkdownRendering;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.TranscriptProjection;
using Xunit;
using Xunit.Abstractions;

namespace Urd.Backend.Tests.TranscriptProjection;

public sealed class TranscriptSimplifiedProjectionTests(ITestOutputHelper output) {
  private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);
  private static readonly TranscriptFoldOptions Closed = new(new HashSet<Guid>());

  [Fact]
  public async Task LiveAppendsAndSavedReopenMatchWholeMarkdownWithLateReference() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Guid reply = Guid.NewGuid();
    var anchor = new TranscriptSourceAnchor(new(run.ExecutionId, reply, TranscriptEntryKind.Text, 0), 0);
    const string head = "# Heading\n\n> **bold** [jump][ref]\n\n";
    const string tail = "[ref]: https://example.test/late \"title\"\n";
    var target = new TranscriptProjectionTarget(TranscriptProjectionTargetKind.Anchor, anchor);
    TranscriptMarkdownBlock[] finished;

    await using (var reader = store.OpenTranscriptProjection(warmLegacy: false)) {
      Assert.True(store.LlmResponses.Append(run, new(request, reply, 0, head, false)));
      var initial = Blocks(await ReadReady(reader, session, target), reply);
      Assert.NotEmpty(initial);
      Assert.True(store.LlmResponses.Append(run, new(request, reply, 1, tail, true)));
      finished = Blocks(await ReadReady(reader, session, target), reply);
      Assert.NotEmpty(finished);
      Assert.Contains(finished.SelectMany(block => block.Contexts), context => context.Kind == MarkdownElementKind.Link);
      Assert.Contains(finished.SelectMany(block => block.Contexts), context => context.Kind == MarkdownElementKind.Strong);
      Assert.Contains(finished.SelectMany(block => block.Values), value => value.Kind == MarkdownValueKind.Destination
          && value.Text == "https://example.test/late");
      AssertMatchesWholeFormat(head + tail, finished);
    }

    await using var reopened = store.OpenTranscriptProjection(warmLegacy: false);
    var saved = Blocks(await ReadReady(reopened, session, target), reply);
    Assert.Equal(finished.Select(TranscriptMarkdownFormatter.Encode), saved.Select(TranscriptMarkdownFormatter.Encode));
  }

  [Fact]
  public async Task HugeFormattedSeekMatchesWholeSourceAfterReopenAndCacheLoss() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Guid reply = Guid.NewGuid();
    string paragraph = "> **bold** [late][ref] " + new string('x', 980) + "\n\n";
    string source = string.Concat(Enumerable.Repeat(paragraph, 5200)) + "[ref]: https://example.test/late\n";
    AppendChunks(store, run, request, reply, source, closed: true);
    var entry = new TranscriptEntryRef(run.ExecutionId, reply, TranscriptEntryKind.Text, 0);
    var anchor = new TranscriptSourceAnchor(entry, Encoding.UTF8.GetByteCount(paragraph) * 2600);
    var target = new TranscriptProjectionTarget(TranscriptProjectionTargetKind.Anchor, anchor);
    byte[][] expected;

    await using (var reader = store.OpenTranscriptProjection(warmLegacy: false)) {
      using var process = Process.GetCurrentProcess();
      process.Refresh();
      long initialWorkingSet = process.WorkingSet64;
      long allocatedBefore = GC.GetTotalAllocatedBytes();
      long started = Stopwatch.GetTimestamp();
      var blocks = Blocks(await ReadReady(reader, session, target), reply);
      process.Refresh();
      output.WriteLine("5 MiB cold seek: {0:F0} ms; {1:N0} bytes allocated; process working set before {2:N0}, after {3:N0}, peak {4:N0} bytes.",
          Stopwatch.GetElapsedTime(started).TotalMilliseconds, GC.GetTotalAllocatedBytes() - allocatedBefore,
          initialWorkingSet, process.WorkingSet64, process.PeakWorkingSet64);
      Assert.NotEmpty(blocks);
      Assert.Contains(blocks, block => block.Source.Start <= anchor.Utf8Offset && block.Source.End >= anchor.Utf8Offset);
      Assert.Contains(blocks.SelectMany(block => block.Contexts), context => context.Kind == MarkdownElementKind.Strong);
      Assert.Contains(blocks.SelectMany(block => block.Contexts), context => context.Kind == MarkdownElementKind.Link);
      AssertMatchesWholeFormat(source, blocks);
      expected = blocks.Select(TranscriptMarkdownFormatter.Encode).ToArray();
    }

    int duplicateFormats = 0;
    await using (var reopened = store.OpenTranscriptProjection((id, _, _) => {
      if (id == reply) Interlocked.Increment(ref duplicateFormats);
    }, warmLegacy: false)) {
      var blocks = Blocks(await ReadReady(reopened, session, target), reply);
      Assert.Equal(expected, blocks.Select(TranscriptMarkdownFormatter.Encode));
    }
    Assert.Equal(0, Volatile.Read(ref duplicateFormats));
    foreach (string file in Directory.GetFiles(Path.GetDirectoryName(database.Path)!, "urd.sqlite.transcript-cache.sqlite.simple.v*"))
      File.Delete(file);
    await using var rebuilt = store.OpenTranscriptProjection(warmLegacy: false);
    var afterLoss = Blocks(await ReadReady(rebuilt, session, target), reply);
    Assert.Equal(expected, afterLoss.Select(TranscriptMarkdownFormatter.Encode));
  }

  [Fact]
  public async Task OrdinaryViewportDoesNotWaitForLockedCacheWriterAndDisposeDrainsIt() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Guid reply = Guid.NewGuid();
    Assert.True(store.LlmResponses.Append(run, new(request, reply, 0, "**ordinary**", true)));
    var target = new TranscriptProjectionTarget(TranscriptProjectionTargetKind.Anchor,
        new(new(run.ExecutionId, reply, TranscriptEntryKind.Text, 0), 0));
    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
      DataSource = database.Path + $".transcript-cache.sqlite.simple.v{TranscriptSimplifiedMessages.RepresentationVersion}",
      Pooling = false,
    }.ToString());
    bool locked = false;
    byte[][] expected;
    await using (var reader = store.OpenTranscriptProjection((id, _, _) => {
      if (id != reply) return;
      connection.Open();
      using var command = connection.CreateCommand();
      command.CommandText = "BEGIN EXCLUSIVE;";
      command.ExecuteNonQuery();
      locked = true;
    }, warmLegacy: false)) {
      try {
        var window = await Task.Run(() => ReadReady(reader, session, target)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(locked);
        var blocks = Blocks(window, reply);
        Assert.NotEmpty(blocks);
        expected = blocks.Select(TranscriptMarkdownFormatter.Encode).ToArray();
      } finally {
        if (locked) {
          using var command = connection.CreateCommand();
          command.CommandText = "ROLLBACK;";
          await command.ExecuteNonQueryAsync();
        }
      }
    }

    int duplicateFormats = 0;
    await using (var reopened = store.OpenTranscriptProjection((id, _, _) => {
      if (id == reply) Interlocked.Increment(ref duplicateFormats);
    }, warmLegacy: false)) {
      var blocks = Blocks(await ReadReady(reopened, session, target), reply);
      Assert.Equal(expected, blocks.Select(TranscriptMarkdownFormatter.Encode));
    }
    Assert.Equal(0, Volatile.Read(ref duplicateFormats));
  }

  [Fact]
  public async Task HugeLiveFormattingPublishesAProvisionalPrefixAndNeverUsesItAfterClosure() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Guid reply = Guid.NewGuid();
    string head = "[late][ref]\n\n" + string.Concat(Enumerable.Repeat("**content** " + new string('x', 1000) + "\n\n", 5200));
    const string tail = "[ref]: https://example.test/finished\n";
    int nextChunk = AppendChunks(store, run, request, reply, head, closed: false);
    var target = new TranscriptProjectionTarget(TranscriptProjectionTargetKind.Anchor,
        new(new(run.ExecutionId, reply, TranscriptEntryKind.Text, 0), 0));
    var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var release = new ManualResetEventSlim();
    using var releaseSecond = new ManualResetEventSlim();
    int calls = 0;
    await using var reader = store.OpenTranscriptProjection((id, lowPriority, cancellation) => {
      if (id != reply) return;
      switch (Interlocked.Increment(ref calls)) {
        case 1:
          entered.TrySetResult(lowPriority);
          release.Wait(cancellation);
          break;
        case 2:
          second.TrySetResult();
          releaseSecond.Wait(cancellation);
          break;
      }
    }, warmLegacy: false);
    try {
      Assert.IsType<TranscriptWindowResult.Deferred>(await Read(reader, session, target).WaitAsync(Timeout));
      Assert.True(await entered.Task.WaitAsync(Timeout));
      const string liveAppend = "new paragraph\n\n";
      Assert.True(store.LlmResponses.Append(run, new(request, reply, nextChunk++, liveAppend, false)));
      for (int i = 0; i < 5; i++)
        Assert.IsType<TranscriptWindowResult.Deferred>(await Read(reader, session, target).WaitAsync(Timeout));
      Assert.Equal(1, Volatile.Read(ref calls));
      await AssertOrdinaryViewportProgresses(store, reader);
      release.Set();
      await second.Task.WaitAsync(Timeout);
      var provisional = await ReadReady(reader, session, target);
      Assert.True(provisional.ProjectionPending);
      Assert.DoesNotContain(Blocks(provisional, reply).SelectMany(block => block.Contexts),
          context => context.Kind == MarkdownElementKind.Link);

      Assert.True(store.LlmResponses.Append(run, new(request, reply, nextChunk, tail, true)));
      Assert.IsType<TranscriptWindowResult.Deferred>(await Read(reader, session, target).WaitAsync(Timeout));
      releaseSecond.Set();
      var finished = await ReadReady(reader, session, target);
      Assert.False(finished.ProjectionPending);
      var blocks = Blocks(finished, reply);
      Assert.Contains(blocks.SelectMany(block => block.Contexts), context => context.Kind == MarkdownElementKind.Link);
      AssertMatchesWholeFormat(head + liveAppend + tail, blocks);
    } finally {
      release.Set();
      releaseSecond.Set();
    }
  }

  [Fact]
  public async Task SimplifiedRowsUseAuthoritativeHistoryEvenWhenAnOldPageWasCached() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Guid reply = Guid.NewGuid();
    Assert.True(store.LlmResponses.Append(run, new(request, reply, 0, "discarded reply", true)));
    var anchor = new TranscriptSourceAnchor(new(run.ExecutionId, reply, TranscriptEntryKind.Text, 0), 0);
    var target = new TranscriptProjectionTarget(TranscriptProjectionTargetKind.Anchor, anchor);
    await using var reader = store.OpenTranscriptProjection(warmLegacy: false);
    Assert.NotEmpty(Blocks(await ReadReady(reader, session, target), reply));

    Assert.Equal((true, true), store.LlmResponses.DiscardProvisionalResponse(run, request));
    await Assert.ThrowsAsync<KeyNotFoundException>(() => Read(reader, session, target));
    var remaining = await ReadReady(reader, session, new(TranscriptProjectionTargetKind.Tail));
    Assert.DoesNotContain(remaining.Rows, row => row.Entry.Entry == anchor.Entry);
    database.ForceHistoryRevision(1);
    await Assert.ThrowsAsync<HistoryRevisionConflictException>(() => Read(reader, session, new(TranscriptProjectionTargetKind.Tail)));
  }

  [Fact]
  public async Task OversizedAttributesNeverRequireSupportOrChangeTheFormattedBody() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Guid reply = Guid.NewGuid();
    string fullLink = "https://example.test/" + new string('a', 800);
    string overlongPath = new('z', 4200);
    string source = $"[ordinary]({fullLink}) [**long label**](https://example.test/{overlongPath}) ![picture alt]({overlongPath})\n\n"
        + $"~~~{new string('x', 1000)}\nvar code = 1;\n~~~\n";
    Assert.True(store.LlmResponses.Append(run, new(request, reply, 0, source, true)));
    await using var reader = store.OpenTranscriptProjection(warmLegacy: false);
    var window = await ReadReady(reader, session, new(TranscriptProjectionTargetKind.Tail));
    Assert.Null(window.Support);
    var blocks = Blocks(window, reply);
    Assert.NotEmpty(blocks);
    Assert.All(blocks, block => {
      Assert.True(TranscriptMarkdownFormatter.Encode(block).Length <= 16 * 1024);
      Assert.All(block.Values, value => Assert.Null(value.Key));
    });
    Assert.Equal(fullLink, Assert.Single(blocks.SelectMany(block => block.Values), value =>
        value.Kind == MarkdownValueKind.Destination).Text);
    Assert.DoesNotContain(blocks.SelectMany(block => block.Values), value => value.Kind == MarkdownValueKind.Language);
    Assert.Contains(blocks.SelectMany(block => block.Contexts), context => context.Kind == MarkdownElementKind.Strong);
    Assert.Contains(blocks.SelectMany(block => block.Contexts), context => context.Kind == MarkdownElementKind.Image);
    Assert.Contains(blocks.SelectMany(block => block.Text), part => part.Text == "picture alt");
    Assert.Contains(blocks.SelectMany(block => block.Text), part => part.Text == "var code = 1;");
  }

  private static async Task AssertOrdinaryViewportProgresses(UrdStore store, TranscriptProjectionReader reader) {
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Guid reply = Guid.NewGuid();
    Assert.True(store.LlmResponses.Append(run, new(request, reply, 0, "**ordinary**", true)));
    Assert.NotEmpty(Blocks(await ReadReady(reader, session, new(TranscriptProjectionTargetKind.Tail)), reply));
  }

  private static int AppendChunks(UrdStore store, Urd.Core.Execution.ExecutionIdentity run, Guid request,
      Guid reply, string source, bool closed) {
    int index = 0;
    for (int offset = 0; offset < source.Length; offset += 8000) {
      int length = Math.Min(8000, source.Length - offset);
      Assert.True(store.LlmResponses.Append(run, new(request, reply, index++, source.Substring(offset, length),
          closed && offset + length == source.Length)));
    }
    return index;
  }

  private static Task<TranscriptWindowResult> Read(TranscriptProjectionReader reader, Guid session,
      TranscriptProjectionTarget target) => reader.ReadSimplifiedWindowAsync(session, 0, target, Closed, null,
          TranscriptProjectionReader.WindowBlocks, default);

  private static async Task<TranscriptBlockWindow> ReadReady(TranscriptProjectionReader reader, Guid session,
      TranscriptProjectionTarget target) {
    using var deadline = new CancellationTokenSource(Timeout);
    while (!deadline.IsCancellationRequested) {
      var result = await Read(reader, session, target).WaitAsync(deadline.Token);
      if (result is TranscriptWindowResult.Ready ready)
        return ready.Window;
      Assert.IsType<TranscriptWindowResult.Deferred>(result);
      await Task.Delay(20, deadline.Token);
    }
    throw new TimeoutException("Simplified projection did not become ready.");
  }

  private static TranscriptMarkdownBlock[] Blocks(TranscriptBlockWindow window, Guid reply) => window.Blocks
      .Select(block => block.Markdown).OfType<TranscriptMarkdownBlock>()
      .Where(block => block.Identity.MessageId == reply).ToArray();

  private static void AssertMatchesWholeFormat(string source, TranscriptMarkdownBlock[] blocks) {
    var oracle = TranscriptMarkdownFormatter.Format(source, blocks[0].Identity)
        .Where(block => block.Kind == TranscriptMarkdownBlockKind.Markdown)
        .Select((block, index) => block with { Order = index }).ToArray();
    Assert.All(blocks, block => Assert.Equal(TranscriptMarkdownFormatter.Encode(oracle[block.Order]),
        TranscriptMarkdownFormatter.Encode(block)));
  }
}
