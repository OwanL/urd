using System.Globalization;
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
    await using var projection = TranscriptProjectionReader.Open(store);
    var closed = new TranscriptFoldOptions(new HashSet<Guid>());
    var opened = new TranscriptFoldOptions(new HashSet<Guid> { turn.Run.ExecutionId });
    var target = new TranscriptWatchTarget("anchor", hidden, 0);

    var marker = await ReadReadyAsync(target, closed);
    Assert.Equal(turn.First, marker.Anchor!.Entry);
    Assert.Equal(TranscriptBlockKind.WorkedFor, Assert.Single(marker.Blocks).Kind);
    AssertPublishedGeometry(marker);
    Assert.Equal(256, marker.Projection.Target!.Weight);

    string? after = TranscriptWatchTarget.FormatCursor(marker.After);
    Assert.Equal(string.Create(CultureInfo.InvariantCulture,
        $"n:1:0:{turn.First.ExecutionId:N}:{turn.First.EntryId:N}:{(int)turn.First.Kind}:0"), after);
    var answer = await ReadReadyAsync(new("after", Cursor: after), closed);
    Assert.Equal(turn.Answer, answer.Anchor!.Entry);
    Assert.Null(answer.After);
    var previous = await ReadReadyAsync(new("before", Cursor: TranscriptWatchTarget.FormatCursor(answer.Before)), closed);
    Assert.Equal(turn.First, previous.Anchor!.Entry);

    var openMarker = await ReadReadyAsync(new("anchor", turn.First, 0), opened);
    AssertPublishedGeometry(openMarker);
    Assert.True(openMarker.Projection.Target!.Weight > marker.Projection.Target.Weight);

    var original = await ReadReadyAsync(target, opened);
    Assert.Equal(hidden, original.Anchor!.Entry);
    Assert.Equal(TranscriptBlockKind.Tool, Assert.Single(original.Blocks).Kind);
    AssertPublishedGeometry(original);

    static void AssertPublishedGeometry(TranscriptBlockWindow viewport) {
      var update = TranscriptViewportUpdate.Snapshot(viewport, TranscriptViewportUpdate.Versions(viewport));
      var row = Assert.Single(JsonSerializer.SerializeToElement(update.Window, TranscriptFrame.Json)
          .GetProperty("rows").EnumerateArray());
      var position = viewport.Projection.Target!;
      Assert.Equal(position.PrefixWeight, row.GetProperty("prefixWeight").GetInt64());
      Assert.Equal(position.Weight, row.GetProperty("weight").GetInt64());
    }

    async Task<TranscriptBlockWindow> ReadReadyAsync(TranscriptWatchTarget requested, TranscriptFoldOptions folds) =>
        Assert.IsType<TranscriptWindowResult.Ready>(await projection.ReadWindowAsync(session, 0, requested.Read(0), folds, 1,
            CancellationToken.None)).Window;
  }
}
