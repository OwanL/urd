using Urd.Backend.Tests.Support;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Xunit;

namespace Urd.Backend.Tests.Storage;

public sealed class FoldedTranscriptPositionTests {
  [Fact]
  public void FoldingChangesTopologyOnlyAtSettlementAndRestoresAfterReopen() {
    using var database = new TemporaryDatabase();
    var closed = new HashSet<Guid>();
    Guid session;
    TranscriptWorkFixture turn;
    TranscriptEntryRef hidden;
    TranscriptPositionWindow collapsed;
    using (UrdStore store = UrdStore.Open(database.Path)) {
      session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
      turn = TranscriptWorkFixture.Append(store, session, toolCount: 2);
      TranscriptPositionWindow live = store.Positions.LocateFraction(session, 0, 0, closed);
      Assert.Equal(0L, live.WorkVersion);
      Assert.All(live.Entries, entry => Assert.Null(entry.Work));
      hidden = live.Entries.First(entry => entry.Position.Entry.Kind == TranscriptEntryKind.Tool).Position.Entry;
      turn.Settle(store, workingMs: 1450);

      collapsed = store.Positions.LocateEntry(session, 0, hidden, closed);
      Assert.True(collapsed.WorkVersion > 0);
      Assert.True(collapsed.State.PositionVersion > live.State.PositionVersion);
      Assert.Equal(turn.First, collapsed.Target!.Entry);
      Assert.Equal(3L, collapsed.State.EntryCount);
      TranscriptPositionedEntry opener = Assert.Single(collapsed.Entries, entry => entry.Work is not null);
      Assert.Equal(live.Entries.Single(entry => entry.Position.Entry == turn.First).Descriptor, opener.Descriptor);
      Assert.Equal(new TranscriptWork(turn.Run.ExecutionId, turn.First, true, 1450), opener.Work);
      Assert.Equal(256L, opener.Position.Weight);
      Assert.Null(collapsed.Entries.Single(entry => entry.Position.Entry == turn.Answer).Work);

      TranscriptPositionWindow raw = store.Positions.LocateEntry(session, 0, hidden);
      Assert.Null(raw.WorkVersion);
      Assert.Equal(live.State.EntryCount, raw.State.EntryCount);
      Assert.Equal(live.State.TotalWeight, raw.State.TotalWeight);
      Assert.Equal(hidden, raw.Target!.Entry);
      Assert.All(raw.Entries, entry => Assert.Null(entry.Work));
    }

    using UrdStore reopened = UrdStore.Open(database.Path);
    TranscriptPositionWindow restored = reopened.Positions.LocateEntry(session, 0, hidden, closed);
    Assert.Equal(collapsed.WorkVersion, restored.WorkVersion);
    Assert.Equal(collapsed.State, restored.State);
    Assert.Equal(collapsed.Entries, restored.Entries);
    Assert.Equal(collapsed.Target, restored.Target);
    TranscriptPositionWindow expanded = reopened.Positions.LocateEntry(session, 0, hidden, new HashSet<Guid> { turn.Run.ExecutionId });
    Assert.Equal(collapsed.WorkVersion, expanded.WorkVersion);
    Assert.Equal(hidden, expanded.Target!.Entry);
    Assert.Equal(new TranscriptWork(turn.Run.ExecutionId, turn.First, false, 1450),
        expanded.Entries.Single(entry => entry.Position.Entry == hidden).Work);
    Assert.Throws<HistoryRevisionConflictException>(() => reopened.Positions.LocateEntry(session, 1,
        hidden with { HistoryRevision = 1, EntryId = Guid.NewGuid() }, closed));
  }

  [Fact]
  public void SparseExpansionSeeksAcrossLongFoldsAndKeepsTheActiveTailRaw() {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    TranscriptWorkFixture first = TranscriptWorkFixture.Append(store, session, toolCount: 82);
    first.Settle(store);
    TranscriptWorkFixture second = TranscriptWorkFixture.Append(store, session, toolCount: 100);
    second.Settle(store, workingMs: 2100);
    var live = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, live), text = Guid.NewGuid();
    Assert.True(store.LlmResponses.Append(live, new(request, text, 0, "tail", false)));
    Guid otherSession = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    TranscriptWorkFixture foreign = TranscriptWorkFixture.Append(store, otherSession, toolCount: 2);
    foreign.Settle(store);
    var opened = Enumerable.Range(0, 4096).Select(_ => Guid.NewGuid()).ToHashSet();
    opened.UnionWith([second.Run.ExecutionId, foreign.Run.ExecutionId, live.ExecutionId]);
    TranscriptPositionWindow beforeGrowth = store.Positions.LocateFraction(session, 0, 1, opened);
    Assert.True(store.LlmResponses.Append(live, new(request, text, 1, "é", false)));

    TranscriptPositionWindow afterGrowth = store.Positions.LocateFraction(session, 0, 1, opened);
    Assert.Equal(beforeGrowth.WorkVersion, afterGrowth.WorkVersion);
    Assert.Equal(beforeGrowth.State.EntryCount, afterGrowth.State.EntryCount);
    Assert.Equal(beforeGrowth.State.TotalWeight + 2, afterGrowth.State.TotalWeight);
    Assert.Equal(beforeGrowth.Target!.Weight + 2, afterGrowth.Target!.Weight);
    Assert.Equal(text, afterGrowth.Target.Entry.EntryId);
    TranscriptPositionedEntry tail = afterGrowth.Entries[^1];
    Assert.Null(tail.Work);
    Assert.False(tail.Descriptor.Text!.IsClosed);
    Assert.Equal(2, tail.Descriptor.Text.AvailableThrough.SegmentIndex);

    TranscriptPosition[] raw = ReadRawPositions(store, session);
    var expected = new List<TranscriptPosition>();
    long prefix = 0;
    foreach (TranscriptPosition position in raw) {
      if (position.Entry.ExecutionId == first.Run.ExecutionId
          && position.Entry.Kind != TranscriptEntryKind.User && position.Entry != first.First && position.Entry != first.Answer)
        continue;
      long weight = position.Weight;
      if (position.Entry == first.First) weight = 256;
      else if (position.Entry == second.First) weight += 256;
      expected.Add(position with { Rank = expected.Count, Weight = weight, PrefixWeight = prefix });
      prefix += weight;
    }

    // Seek to both ends of the header extent and far enough into expanded work that the
    // opener is no longer in the window. We still get the original opener's exact ref.
    foreach (int index in new[] { 0, 1, 2, 4, 5, 21, 44, 60, 86, expected.Count - 1 }) {
      TranscriptPosition target = expected[index];
      foreach (long offset in new[] { target.PrefixWeight, target.PrefixWeight + target.Weight - 1 }) {
        TranscriptPositionWindow window = store.Positions.LocateFraction(session, 0, (offset + 0.5) / prefix, opened);
        Assert.Equal(expected.Count, window.State.EntryCount);
        Assert.Equal(prefix, window.State.TotalWeight);
        AssertProjectedWindow(expected, index, window);
      }
    }

    TranscriptEntryRef hidden = raw.First(position => position.Entry.ExecutionId == first.Run.ExecutionId
        && position.Entry.Kind == TranscriptEntryKind.Tool).Entry;
    AssertProjectedWindow(expected, 1, store.Positions.LocateEntry(session, 0, hidden, opened));
    TranscriptPositionWindow deep = store.Positions.LocateEntry(session, 0, expected[60].Entry, opened);
    AssertProjectedWindow(expected, 60, deep);
    Assert.DoesNotContain(deep.Entries, entry => entry.Position.Entry == second.First);
    Assert.Equal(new TranscriptWork(second.Run.ExecutionId, second.First, false, 2100),
        deep.Entries.Single(entry => entry.Position == deep.Target).Work);
  }

  [Fact]
  public void ProjectionSeeksTheClosedIndexAndOnlyReadsSelectedRawRanges() {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;

    Check(TranscriptFoldIndex.ThroughClosedRankSql,
        "transcript_fold_positions_rank", "history_revision=? AND closed_rank<?", ("$coordinate", 42L));
    Check(TranscriptFoldIndex.ThroughClosedWeightSql,
        "transcript_fold_positions_weight", "history_revision=? AND closed_weight<?", ("$coordinate", 4200L));
    Check(TranscriptFoldIndex.PageSql,
        "transcript_fold_positions_rank", "closed_rank>? AND closed_rank<?", ("$after", 42L), ("$last", 102L));
    Check(TranscriptFoldIndex.ThroughRawRankSql,
        "transcript_folds_history_order", "first_entry_ordinal<?", ("$coordinate", 42L));
    Check(TranscriptFoldIndex.ThroughRawRankSql,
        "sqlite_autoindex_transcript_positions", "history_revision=? AND rank=?", ("$coordinate", 42L));
    Check(TranscriptFoldIndex.OpenSql,
        "sqlite_autoindex_transcript_folds", "(run_id=?)", ("$open_work", "[]"));
    Check(FoldedTranscriptPositionReader.RawRankAtWeightSql,
        "transcript_positions_weight", "history_revision=? AND prefix_weight<?", ("$offset", 4200L));
    Check(FoldedTranscriptPositionReader.PagePositionsSql,
        "sqlite_autoindex_transcript_positions", "rank>? AND rank<?", ("$ranges", "[[3,3],[41,99]]"));
    Check(FoldedTranscriptPositionReader.PagePositionsSql,
        "sqlite_autoindex_transcript_folds", "run_id=?", ("$ranges", "[[3,3],[41,99]]"));

    void Check(string sql, string index, string bounds, params (string Name, object Value)[] parameters) {
      string[] plan = database.ExplainQueryPlan(sql, [("$session", session), ("$revision", 0L), .. parameters]);
      Assert.Contains(plan, step => step.StartsWith("SEARCH ", StringComparison.Ordinal)
          && step.Contains(index, StringComparison.Ordinal) && step.Contains(bounds, StringComparison.Ordinal));
      Assert.DoesNotContain(plan, step => step.StartsWith("SCAN ", StringComparison.Ordinal)
          && !step.Contains("VIRTUAL TABLE INDEX", StringComparison.Ordinal));
    }
  }

  private static void AssertProjectedWindow(List<TranscriptPosition> expected, int index, TranscriptPositionWindow window) {
    int first = Math.Max(0, Math.Min(index - 29, expected.Count - 60));
    TranscriptPosition[] slice = expected.Skip(first).Take(60).ToArray();
    Assert.Equal(expected[index], window.Target);
    Assert.Equal(slice, window.Entries.Select(entry => entry.Position));
    Assert.Equal(slice.Select(position => position.Entry), window.Entries.Select(entry => entry.Descriptor.Entry));
    Assert.Equal(first > 0, window.HasBefore);
    Assert.Equal(first + slice.Length < expected.Count, window.HasAfter);
  }

  private static TranscriptPosition[] ReadRawPositions(UrdStore store, Guid session) {
    TranscriptPositionWindow window = store.Positions.LocateFraction(session, 0, 1);
    var rows = new SortedDictionary<long, TranscriptPosition>();
    while (true) {
      foreach (TranscriptPositionedEntry entry in window.Entries)
        rows[entry.Position.Rank] = entry.Position;
      if (!window.HasBefore)
        return [.. rows.Values];
      window = store.Positions.Locate(session, 0, window.Entries[0].Position.PrefixWeight - 1);
    }
  }
}
