using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.TranscriptProjection;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class TranscriptFoldViewportTests {
  [Fact]
  public async Task FoldNeighborsSkipHiddenEntriesAndCanonicalizeHiddenAnchors() {
    using var database = new TemporaryDatabase();
    using var store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var turn = TranscriptWorkFixture.Append(store, session, 2);
    turn.Settle(store);
    var hidden = store.Positions.LocateFraction(session, 0, 0).Entries
        .First(row => row.Position.Entry.Kind == TranscriptEntryKind.Tool).Position.Entry;
    await using var projection = store.OpenTranscriptProjection();
    var viewports = new TranscriptViewportReader(store, projection);
    var closed = new TranscriptFoldOptions(new HashSet<Guid>());
    var opened = new TranscriptFoldOptions(new HashSet<Guid> { turn.Run.ExecutionId });
    var target = new TranscriptWatchTarget("anchor", hidden, 0);

    var marker = await ReadReadyAsync(target, closed);
    Assert.Equal(turn.First, marker.Anchor!.Entry);
    Assert.Equal(TranscriptBlockKind.WorkedFor, Assert.Single(marker.Window.Blocks).Kind);
    AssertPublishedGeometry(marker);
    Assert.Equal(256, marker.Window.Projection.Target!.Weight);

    var answer = await ReadReadyAsync(new("after", Cursor: marker.AfterCursor), closed);
    Assert.Equal(turn.Answer, answer.Anchor!.Entry);
    Assert.Null(answer.AfterCursor);
    var previous = await ReadReadyAsync(new("before", Cursor: answer.BeforeCursor), closed);
    Assert.Equal(turn.First, previous.Anchor!.Entry);

    var openMarker = await ReadReadyAsync(new("anchor", turn.First, 0), opened);
    AssertPublishedGeometry(openMarker);
    Assert.True(openMarker.Window.Projection.Target!.Weight > marker.Window.Projection.Target.Weight);

    var original = await ReadReadyAsync(target, opened);
    Assert.Equal(hidden, original.Anchor!.Entry);
    Assert.Equal(TranscriptBlockKind.Tool, Assert.Single(original.Window.Blocks).Kind);
    AssertPublishedGeometry(original);

    static void AssertPublishedGeometry(TranscriptViewport viewport) {
      var update = TranscriptViewportUpdate.Snapshot(viewport, TranscriptViewportUpdate.Versions(viewport));
      var row = Assert.Single(JsonSerializer.SerializeToElement(update.Window, TranscriptFrame.Json)
          .GetProperty("rows").EnumerateArray());
      var position = viewport.Window.Projection.Target!;
      Assert.Equal(position.PrefixWeight, row.GetProperty("prefixWeight").GetInt64());
      Assert.Equal(position.Weight, row.GetProperty("weight").GetInt64());
    }

    async Task<TranscriptViewport> ReadReadyAsync(TranscriptWatchTarget requested, TranscriptFoldOptions folds) =>
        Assert.IsType<TranscriptViewport>((await viewports.ReadFoldedAsync(session, 0, requested, folds, 1,
            retry: false, CancellationToken.None)).Viewport);
  }
}
