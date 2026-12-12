using Urd.Backend.Tests.Support;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.TranscriptProjection;
using Xunit;

namespace Urd.Backend.Tests.TranscriptProjection;

public sealed class TranscriptFoldProjectionTests {
  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public void PresentedQuestionInsideCompletedWorkFoldsAndSeeksWithItsRun(bool initialQuestion) {
    using var database = new TemporaryDatabase();
    using var store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var (turn, questionRef) = TranscriptWorkFixture.AppendWithAgentQuestion(store, session, initialQuestion);
    turn.Settle(store);
    var target = new TranscriptProjectionTarget(TranscriptProjectionTargetKind.Anchor, new(questionRef, 0));
    var closed = store.TranscriptSources.ReadProjected(session, 0, target, new(new HashSet<Guid>()), 30);
    Assert.Equal(turn.First, closed.Projection.Target!.Entry);
    Assert.DoesNotContain(closed.Entries, row => row.Entry.Entry == questionRef);
    var opened = store.TranscriptSources.ReadProjected(session, 0, target, new(new HashSet<Guid> { turn.Run.ExecutionId }), 30);
    Assert.Equal(questionRef, opened.Projection.Target!.Entry);
    var questionRow = Assert.Single(opened.Entries, row => row.Entry.Entry == questionRef);
    Assert.NotNull(questionRow.Fold);
    Assert.NotNull(questionRow.Entry.AgentQuestion);
    Assert.Null(Assert.Single(opened.Entries, row => row.Entry.Entry.Kind == TranscriptEntryKind.User
        && row.Entry.Entry != questionRef).Fold);
    var next = store.TranscriptSources.ReadProjected(session, 0,
        new(TranscriptProjectionTargetKind.Neighbor, new(turn.First, 0), Direction: 1), new(new HashSet<Guid>()), 30);
    Assert.Equal(turn.Answer, Assert.IsType<TranscriptPosition>(next.Projection.Target).Entry);
  }

  [Fact]
  public async Task HiddenAnchorResolvesToMarkerAndOpeningShowsTheOriginalEntry() {
    using var database = new TemporaryDatabase();
    using var store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var turn = TranscriptWorkFixture.Append(store, session, 2);
    turn.Settle(store, workingMs: 1450);
    var hidden = store.Positions.LocateFraction(session, 0, 0).Entries
        .First(row => row.Position.Entry.Kind == TranscriptEntryKind.Tool).Position.Entry;
    var target = new TranscriptProjectionTarget(TranscriptProjectionTargetKind.Anchor, new(hidden, 0));
    await using var reader = TranscriptProjectionReader.Open(store);

    var closed = await Read(reader, session, target, []);
    Assert.Equal(turn.First, closed.Projection.Target!.Entry);
    Assert.Equal(new TranscriptSourceAnchor(turn.First, 0), closed.Anchor);
    var marker = Assert.Single(closed.Blocks, block => block.Kind == TranscriptBlockKind.WorkedFor);
    Assert.Equal(turn.First, Assert.Single(closed.Rows, row => row.EntryOrder == marker.EntryOrder).Entry.Entry);
    Assert.DoesNotContain(closed.Rows, row => row.Entry.Entry == hidden);
    Assert.DoesNotContain(closed.Blocks, block => block.Kind == TranscriptBlockKind.Tool);

    var opened = await Read(reader, session, target, [turn.Run.ExecutionId]);
    Assert.Equal(hidden, opened.Projection.Target!.Entry);
    Assert.Equal(new TranscriptSourceAnchor(hidden, 0), opened.Anchor);
    Assert.Contains(opened.Rows, row => row.Entry.Entry == hidden);
    Assert.Equal(2, opened.Blocks.Count(block => block.Kind == TranscriptBlockKind.Tool));
    Assert.Contains(opened.Blocks, block => block.Kind == TranscriptBlockKind.WorkedFor);
  }

  [Fact]
  public async Task PreparationMovesToTheWorkMarkerAcrossSeparateWindows() {
    using var database = new TemporaryDatabase();
    using var store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var turn = TranscriptWorkFixture.Append(store, session, 2);
    Assert.True(store.Prepass.WritePruningProgress(turn.Run, Guid.Empty,
        new("tools", "completed", 2, 1), null, null));
    await using var reader = TranscriptProjectionReader.Open(store);
    var before = await Read(reader, session, new(TranscriptProjectionTargetKind.Tail), []);
    Assert.Contains(before.Rows, row => row.Entry.Preparation?.Any(summary => summary.Category == "tools") == true
        && row.PreparationInWork is null);
    turn.Settle(store);

    var marker = await Read(reader, session, new(TranscriptProjectionTargetKind.Anchor, new(turn.First, 0, Before: true)),
        [], maximumBlocks: 1);
    var markerRow = Assert.Single(marker.Rows);
    Assert.Equal(TranscriptBlockKind.WorkedFor, Assert.Single(marker.Blocks).Kind);
    Assert.Equal("tools", Assert.Single(markerRow.Fold!.Preparation!).Category);
    Assert.DoesNotContain(marker.Rows, row => row.Entry.Entry.Kind == TranscriptEntryKind.User);

    var user = store.Positions.LocateFraction(session, 0, 0).Entries
        .First(row => row.Position.Entry.Kind == TranscriptEntryKind.User).Position.Entry;
    var userWindow = await Read(reader, session, new(TranscriptProjectionTargetKind.Anchor, new(user, 0)),
        [], maximumBlocks: 1);
    var userRow = Assert.Single(userWindow.Rows);
    Assert.Equal("tools", Assert.Single(userRow.PreparationInWork!));
    Assert.Equal("tools", Assert.Single(userRow.Entry.Preparation!).Category);
    Assert.DoesNotContain(userWindow.Blocks, block => block.Kind == TranscriptBlockKind.WorkedFor);
  }

  [Fact]
  public void FoldFactsIncludeAnswerAndUseRawTextExtent() {
    using var database = new TemporaryDatabase();
    using var store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var turn = TranscriptWorkFixture.Append(store, session, 2);
    turn.Settle(store, workingMs: 1450);
    var target = new TranscriptProjectionTarget(TranscriptProjectionTargetKind.Tail);

    foreach (HashSet<Guid> open in new HashSet<Guid>[] { [], [turn.Run.ExecutionId] }) {
      var plan = store.TranscriptSources.ReadProjected(session, 0, target, new(open), 30);
      var first = Assert.Single(plan.Entries, row => row.Entry.Entry == turn.First);
      var answer = Assert.Single(plan.Entries, row => row.Entry.Entry == turn.Answer);
      Assert.Equal(new TranscriptFoldFacts(first.Ordinal, answer.Ordinal, 1450), answer.Fold);
      Assert.Equal(answer.Fold, first.Fold);
      Assert.Equal(6, answer.SourceBytes);
      Assert.Equal(262, answer.ProjectedWeight);
      Assert.Null(Assert.Single(plan.Entries, row => row.Entry.Entry.Kind == TranscriptEntryKind.User).Fold);
      if (open.Count == 0) {
        Assert.True(first.Collapsed);
        Assert.Equal(0, first.SourceBytes);
        Assert.Equal(256, first.ProjectedWeight);
      } else {
        Assert.False(first.Collapsed);
        Assert.Equal(first.SourceBytes + 512, first.ProjectedWeight);
        Assert.All(plan.Entries.Where(row => row.Entry.Entry.Kind == TranscriptEntryKind.Tool),
            row => Assert.Equal(answer.Fold, row.Fold));
      }
    }
  }

  [Fact]
  public async Task FractionAndNeighborSeekInTheVisibleSequence() {
    using var database = new TemporaryDatabase();
    using var store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var turn = TranscriptWorkFixture.Append(store, session, 2);
    turn.Settle(store);
    await using var reader = TranscriptProjectionReader.Open(store);

    var start = await Read(reader, session, new(TranscriptProjectionTargetKind.Fraction, Fraction: 0), []);
    var end = await Read(reader, session, new(TranscriptProjectionTargetKind.Fraction, Fraction: 1), []);
    Assert.Equal(TranscriptEntryKind.User, start.Projection.Target!.Entry.Kind);
    Assert.Equal(turn.Answer, end.Projection.Target!.Entry);
    Assert.Equal(3, end.Projection.State.EntryCount);
    var next = await Read(reader, session, new(TranscriptProjectionTargetKind.Neighbor,
        new(turn.First, 0), Direction: 1), []);
    Assert.Equal(turn.Answer, next.Projection.Target!.Entry);
    var previous = await Read(reader, session, new(TranscriptProjectionTargetKind.Neighbor,
        new(turn.Answer, 0), Direction: -1), []);
    Assert.Equal(turn.First, previous.Projection.Target!.Entry);
  }

  [Fact]
  public async Task BackwardNeighborUsesEndOfPreviousTextAndFillsEarlierRowsFirst() {
    using var database = new TemporaryDatabase();
    using var store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var first = TranscriptWorkFixture.Append(store, session, 2);
    first.Settle(store);
    var second = TranscriptWorkFixture.Append(store, session, 2);
    second.Settle(store);
    var secondPrompt = store.Positions.LocateEntry(session, 0, second.First).Entries
        .First(row => row.Position.Entry.ExecutionId == second.Run.ExecutionId
            && row.Position.Entry.Kind == TranscriptEntryKind.User).Position.Entry;
    await using var reader = TranscriptProjectionReader.Open(store);
    var window = await Read(reader, session,
        new(TranscriptProjectionTargetKind.Neighbor, new(secondPrompt, 0), Direction: -1), [], maximumBlocks: 2);
    Assert.Equal(new TranscriptSourceAnchor(first.Answer, 6, Before: true), window.Anchor);
    Assert.Equal(first.Answer, window.Projection.Target!.Entry);
    Assert.Contains(window.Blocks, block => block.Kind == TranscriptBlockKind.WorkedFor);
    Assert.DoesNotContain(window.Rows, row => row.Entry.Entry == secondPrompt);
    Assert.True(window.HasAfter);
  }

  [Fact]
  public async Task FractionSeeksInsideLargeTextRatherThanItsBeginning() {
    using var database = new TemporaryDatabase();
    using var store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run);
    Guid reply = Guid.NewGuid();
    Assert.True(store.LlmResponses.Append(run, new(request, reply, 0, new string('x', 16_000), true)));
    await using var reader = TranscriptProjectionReader.Open(store);
    var window = await Read(reader, session, new(TranscriptProjectionTargetKind.Fraction, Fraction: 0.5), []);
    var anchor = window.Anchor!;
    Assert.Equal(reply, anchor.Entry.EntryId);
    Assert.InRange(anchor.Utf8Offset, 7_000, 9_000);
    Assert.Contains(window.Blocks, block => block.Markdown is { } text
        && text.Source.Start <= anchor.Utf8Offset && text.Source.End >= anchor.Utf8Offset);
  }

  [Fact]
  public async Task RawPositionsStillIncludeToolsHiddenByProjection() {
    using var database = new TemporaryDatabase();
    using var store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var turn = TranscriptWorkFixture.Append(store, session, 2);
    turn.Settle(store);
    await using var reader = TranscriptProjectionReader.Open(store);

    var legacy = store.Positions.LocateFraction(session, 0, 1);
    Assert.Equal(2, legacy.Entries.Count(row => row.Position.Entry.Kind == TranscriptEntryKind.Tool));
    var folded = await Read(reader, session, new(TranscriptProjectionTargetKind.Tail), []);
    Assert.NotNull(folded.Projection);
    Assert.DoesNotContain(folded.Blocks, block => block.Kind == TranscriptBlockKind.Tool);
  }

  [Fact]
  public async Task ProjectedReadRejectsInvalidBoundsAndOptions() {
    using var database = new TemporaryDatabase();
    using var store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    await using var reader = TranscriptProjectionReader.Open(store);
    var tail = new TranscriptProjectionTarget(TranscriptProjectionTargetKind.Tail);
    var closed = new TranscriptFoldOptions(new HashSet<Guid>());

    await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => reader.ReadWindowAsync(session, 0, tail, closed, 0, default));
    await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => reader.ReadWindowAsync(session, 0, tail, closed,
        TranscriptProjectionReader.MaximumWindowBlocks + 1, default));
    await Assert.ThrowsAsync<ArgumentException>(() => Read(reader, session,
        new(TranscriptProjectionTargetKind.Fraction, Fraction: double.NaN), []));
    await Assert.ThrowsAsync<ArgumentException>(() => Read(reader, session,
        new(TranscriptProjectionTargetKind.Fraction, Fraction: 1.01), []));
    await Assert.ThrowsAsync<ArgumentException>(() => Read(reader, session,
        new(TranscriptProjectionTargetKind.Neighbor), []));
    await Assert.ThrowsAsync<ArgumentException>(() => Read(reader, session, tail, [Guid.Empty]));
    await Assert.ThrowsAsync<ArgumentException>(() => Read(reader, session, tail,
        Enumerable.Range(0, TranscriptFoldOptions.MaximumOpenExecutions + 1).Select(_ => Guid.NewGuid()).ToHashSet()));
    await Assert.ThrowsAsync<ArgumentNullException>(() => reader.ReadWindowAsync(session, 0, tail, null!, 1, default));
  }

  private static async Task<TranscriptBlockWindow> Read(TranscriptProjectionReader reader, Guid session,
      TranscriptProjectionTarget target, HashSet<Guid> open, int maximumBlocks = TranscriptProjectionReader.WindowBlocks) =>
      Assert.IsType<TranscriptWindowResult.Ready>(await reader.ReadWindowAsync(session, 0, target, new(open),
          maximumBlocks, default)).Window;
}
