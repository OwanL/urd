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

    var marker = await viewports.ReadFoldedAsync(session, 0, target, closed, 1, null, default);
    Assert.Equal(turn.First, marker.Anchor!.Entry);
    Assert.Equal(TranscriptProjectedKind.WorkedFor, Assert.Single(marker.Window.Blocks).Kind);

    var answer = await viewports.ReadFoldedAsync(session, 0, new("after", Cursor: marker.AfterCursor), closed, 1, null, default);
    Assert.Equal(turn.Answer, answer.Anchor!.Entry);
    Assert.Null(answer.AfterCursor);
    var previous = await viewports.ReadFoldedAsync(session, 0, new("before", Cursor: answer.BeforeCursor), closed, 1, null, default);
    Assert.Equal(turn.First, previous.Anchor!.Entry);

    var original = await viewports.ReadFoldedAsync(session, 0, target, opened, 1, null, default);
    Assert.Equal(hidden, original.Anchor!.Entry);
    Assert.Equal(TranscriptProjectedKind.Tool, Assert.Single(original.Window.Blocks).Kind);
  }
}
