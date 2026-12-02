using Urd.Backend.Tests.Support;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Xunit;

namespace Urd.Backend.Tests.Storage;

public sealed class MixedFoldWindowTests {
  [Fact]
  public void SparseAndDenseChoicesMatchTheVisibleSequenceAcrossMultipleFolds() {
    using var database = new TemporaryDatabase();
    using UrdStore store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    int[] toolCounts = [1, 0, 7, 23, 2, 0, 18, 11];
    var turns = toolCounts.Select(count => {
      // A lone call saves zero rows and zero weight when closed, but opening it still adds a header.
      var turn = TranscriptWorkFixture.Append(store, session, count, includeCommentary: count != 1);
      turn.Settle(store);
      return turn;
    }).ToArray();
    // This fixture fits in two raw windows, but not in one when enough turns are open.
    var raw = new[] { 0d, 1d }.SelectMany(fraction => store.Positions.LocateFraction(session, 0, fraction).Entries)
        .Select(row => row.Position).DistinctBy(row => row.Entry).OrderBy(row => row.Rank).ToArray();
    Assert.Equal(store.Positions.Summary(session, 0).EntryCount, raw.Length);
    var foreign = TranscriptWorkFixture.Append(store, store.Sessions.CreatePrimary(Guid.NewGuid()).Id, 2);
    foreign.Settle(store);

    foreach (int mask in new[] { 0, 0b1010_0101, 0b0101_1010, 255 }) {
      var open = turns.Where((_, index) => (mask & (1 << index)) != 0).Select(turn => turn.Run.ExecutionId).ToHashSet();
      open.Add(foreign.Run.ExecutionId);
      var projected = Project(raw, turns, open);
      long total = projected[^1].PrefixWeight + projected[^1].Weight;
      var visible = projected.ToDictionary(row => row.Entry);
      for (int i = 0; i < turns.Length; i++) {
        var turn = turns[i];
        if (toolCounts[i] == 0)
          continue;
        var interior = raw.First(row => row.Entry.ExecutionId == turn.Run.ExecutionId && row.Entry.Kind == TranscriptEntryKind.Tool);
        var target = visible.GetValueOrDefault(interior.Entry) ?? visible[turn.First];
        CheckPage(projected, total, target, store.Positions.LocateEntry(session, 0, interior.Entry, open));
        // Check the last weight unit before, and the first one after, each fold's exclusive end.
        var answer = visible[turn.Answer];
        foreach (long rank in new[] { answer.Rank - 1, answer.Rank }) {
          var row = projected[(int)rank];
          double offset = rank == answer.Rank ? row.PrefixWeight + 0.5 : row.PrefixWeight + row.Weight - 0.5;
          CheckPage(projected, total, row, store.Positions.LocateFraction(session, 0, offset / total, open));
        }
      }
    }
  }

  private static List<TranscriptPosition> Project(TranscriptPosition[] raw, TranscriptWorkFixture[] turns, HashSet<Guid> open) {
    var runs = turns.ToDictionary(turn => turn.Run.ExecutionId);
    var result = new List<TranscriptPosition>();
    long prefix = 0;
    foreach (var row in raw) {
      var turn = runs[row.Entry.ExecutionId];
      long weight = row.Weight;
      if (row.Entry == turn.First)
        weight = open.Contains(turn.Run.ExecutionId) ? weight + 256 : 256;
      else if (row.Entry.Kind != TranscriptEntryKind.User && row.Entry != turn.Answer && !open.Contains(turn.Run.ExecutionId))
        continue;
      result.Add(row with { Rank = result.Count, Weight = weight, PrefixWeight = prefix });
      prefix += weight;
    }
    return result;
  }

  private static void CheckPage(List<TranscriptPosition> sequence, long total, TranscriptPosition target, TranscriptPositionWindow page) {
    Assert.Equal(target, page.Target);
    Assert.Equal(sequence.Count, page.State.EntryCount);
    Assert.Equal(total, page.State.TotalWeight);
    int start = Math.Clamp((int)target.Rank - 29, 0, Math.Max(0, sequence.Count - 60));
    Assert.Equal(sequence.Skip(start).Take(60), page.Entries.Select(row => row.Position));
  }
}
