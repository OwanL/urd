using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.TranscriptProjection;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class TranscriptCoverageTests {
  [Theory]
  [InlineData(1, 0, true)]
  [InlineData(192, 191, true)]
  [InlineData(0, 0, false)]
  [InlineData(193, 0, false)]
  [InlineData(24, -1, false)]
  [InlineData(24, 24, false)]
  public void CoverageBoundsAreValidated(int maximum, int before, bool valid) =>
      Assert.Equal(valid, new TranscriptWatchCoverage(maximum, before).IsValid());

  [Fact]
  public async Task SingleBlockAnchorKeepsTextAndCanReachItsMarker() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var turn = TranscriptWorkFixture.Append(store, session, 1);
    turn.Settle(store);
    await using var projection = store.OpenTranscriptProjection();
    var reader = new TranscriptViewportReader(store, projection);
    var folds = new TranscriptFoldOptions(new HashSet<Guid> { turn.Run.ExecutionId });
    var target = await reader.ReadFoldedAsync(session, 0, new("anchor", turn.First, 0), folds,
        1, retry: false, CancellationToken.None);
    var viewport = Assert.IsType<TranscriptViewport>(target.Viewport);
    Assert.Equal(TranscriptBlockKind.Markdown, Assert.Single(viewport.Window.Blocks).Kind);
    Assert.NotNull(viewport.BeforeCursor);
    var previous = await reader.ReadFoldedAsync(session, 0, new("before", Cursor: viewport.BeforeCursor), folds,
        1, retry: false, CancellationToken.None);
    Assert.Equal(TranscriptBlockKind.WorkedFor, Assert.Single(previous.Viewport!.Window.Blocks).Kind);
  }

  [Fact]
  public async Task AnchorIncludesEarlierBlocksInTheSameMessage() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run), message = Guid.NewGuid();
    string text = string.Concat(Enumerable.Repeat("A paragraph with sufficient text.\n\n", 1800));
    string[] chunks = text.Chunk(12_000).Select(chunk => new string(chunk)).ToArray();
    for (int index = 0; index < chunks.Length; index++)
      Assert.True(store.LlmResponses.Append(run, new(request, message, index, chunks[index], index == chunks.Length - 1)));
    Assert.True(store.LlmResponses.CompleteRequest(run, new(request, ExecutionOutcome.Completed)));
    var entry = new TranscriptEntryRef(run.ExecutionId, message, TranscriptEntryKind.Text, 0);
    await using var projection = store.OpenTranscriptProjection();
    var reader = new TranscriptViewportReader(store, projection);
    var folds = new TranscriptFoldOptions(new HashSet<Guid>());
    int offset = text.Length / 2;
    TranscriptViewportResult result;
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    do {
      result = await reader.ReadFoldedAsync(session, 0, new("anchor", entry, offset), folds,
          4, retry: false, timeout.Token, beforeBlocks: 1);
      if (result.Viewport is null && result.Error is null)
        await Task.Delay(20, timeout.Token);
    } while (result.Viewport is null && result.Error is null);
    var viewport = Assert.IsType<TranscriptViewport>(result.Viewport);
    Assert.Equal(offset, viewport.Anchor!.Utf8Offset);
    Assert.Equal(4, viewport.Window.Blocks.Count);
    Assert.Equal(1, viewport.Window.Blocks.Count(block => block.Markdown!.Source.End <= offset));
    Assert.Single(viewport.Window.Rows, row => row.Entry.Entry == entry);
  }

  [Fact]
  public async Task AnchorReservesEarlierRowsAndKeepsItsCanonicalDestination() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var turn = TranscriptWorkFixture.Append(store, session, 20);
    turn.Settle(store);
    var entry = store.Positions.LocateFraction(session, 0, 0.5).Entries
        .Where(row => row.Position.Entry.Kind == TranscriptEntryKind.Tool).Skip(8).First().Position.Entry;
    await using var projection = store.OpenTranscriptProjection();
    var reader = new TranscriptViewportReader(store, projection);
    var folds = new TranscriptFoldOptions(new HashSet<Guid> { turn.Run.ExecutionId });
    var result = await reader.ReadFoldedAsync(session, 0, new("anchor", entry, 0), folds,
        12, retry: false, CancellationToken.None, beforeBlocks: 5);
    var viewport = Assert.IsType<TranscriptViewport>(result.Viewport);
    Assert.Equal(entry, viewport.Anchor!.Entry);
    Assert.Equal(0, viewport.Anchor.Utf8Offset);
    Assert.Equal(12, viewport.Window.Blocks.Count);
    var anchorRow = viewport.Window.Rows.Single(row => row.Entry.Entry == entry);
    Assert.Equal(5, viewport.Window.Blocks.TakeWhile(block => block.EntryOrder != anchorRow.EntryOrder).Count());
  }
}
