using System.Text.Json;
using Microsoft.Data.Sqlite;
using Urd.Core.Execution;
using Urd.Core.Sessions;
using Urd.Core.TranscriptProjection;
using static Urd.Core.Storage.TranscriptFoldIndex;

namespace Urd.Core.Storage;

internal sealed class FoldedTranscriptPositionReader(Database database, TranscriptHistoryReader history) {
  private const int PageSize = TranscriptHistoryReader.PageSize;

  internal const string VersionSql = """
    SELECT first_entry_ordinal FROM transcript_fold_positions
    WHERE session_id = $session AND history_revision = $revision
    ORDER BY first_entry_ordinal DESC LIMIT 1;
    """;
  internal const string RawRankAtWeightSql = """
    SELECT rank FROM transcript_positions
    WHERE session_id = $session AND history_revision = $revision AND prefix_weight <= $offset
    ORDER BY prefix_weight DESC LIMIT 1;
    """;
  internal const string PagePositionsSql = """
    SELECT p.entry_ordinal, p.rank, p.weight, p.prefix_weight, p.kind, m.run_id, m.message_id,
        f.first_entry_ordinal, f.answer_entry_ordinal, r.working_ms
    FROM json_each($ranges) span
    CROSS JOIN transcript_positions p ON p.session_id = $session AND p.history_revision = $revision
        AND p.rank BETWEEN json_extract(span.value, '$[0]') AND json_extract(span.value, '$[1]')
    CROSS JOIN execution_messages m ON m.ordinal = p.entry_ordinal
    LEFT JOIN transcript_folds f ON f.run_id = m.run_id
        AND p.entry_ordinal BETWEEN f.first_entry_ordinal AND f.answer_entry_ordinal
    LEFT JOIN execution_runs r ON r.run_id = f.run_id
    ORDER BY p.rank;
    """;

  internal long Version(SqliteTransaction transaction, TranscriptPositionState state) =>
      database.Scalar<long>(transaction, VersionSql, ("$session", state.SessionId), ("$revision", state.HistoryRevision));

  internal TranscriptPositionWindow Read(SqliteTransaction transaction, TranscriptPositionState state, long workVersion,
      IReadOnlySet<Guid> openWork, double fraction, TranscriptPosition? exact = null,
      int direction = 0, int pageSize = PageSize) {
    Window window = ReadRows(transaction, state, workVersion, openWork, fraction, exact, direction, pageSize);
    return new(window.State, window.Target,
        window.Rows.Select(row => new TranscriptPositionedEntry(row.Descriptor, row.Position, row.Work)).ToArray(),
        window.HasBefore, window.HasAfter, window.Settlements, workVersion);
  }

  internal Window ReadRows(SqliteTransaction transaction, TranscriptPositionState state, long workVersion,
      IReadOnlySet<Guid> openWork, double fraction, TranscriptPosition? exact = null,
      int direction = 0, int pageSize = PageSize) {
    var index = new TranscriptFoldIndex(database, transaction, state);
    Fold? last = workVersion == 0 ? null : index.Last(workVersion);
    var openings = new OpenTranscriptFolds(index.Open(openWork));
    state = state with {
      EntryCount = state.EntryCount - (last?.RankRemovedThrough ?? 0) + openings.RankAdded,
      TotalWeight = state.TotalWeight - (last?.WeightRemovedThrough ?? 0) + openings.WeightAdded
    };
    if (state.EntryCount == 0)
      return new(state, null, [], false, false, []);
    long target = exact is not null
        ? ProjectRank(exact.Rank, index.ThroughRawRank(exact.Rank), index, openings)
        : SeekWeight(transaction, state, index, openings, fraction);
    target += direction;
    if (target < 0 || target >= state.EntryCount)
      throw new KeyNotFoundException("There is no transcript neighbor in that direction.");
    long first = Math.Max(0, Math.Min(target - ((pageSize - 1) / 2), state.EntryCount - pageSize));
    int count = (int)Math.Min(pageSize, state.EntryCount - first);
    PageRow[] selected = SelectPage(index, openings, first, count);
    var ordinals = new List<long>(count);
    var positions = database.Query(transaction, PagePositionsSql, row => {
      int offset = ordinals.Count;
      TranscriptPosition raw = TranscriptPositionReader.Position(row, state.HistoryRevision);
      if (offset >= count || raw.Rank != selected[offset].RawRank)
        throw new InvalidOperationException("Folded transcript positions do not match history order.");
      PageRow pick = selected[offset];
      ordinals.Add(row.Long("entry_ordinal"));
      var projected = raw with {
        Rank = first + offset,
        Weight = pick.Weight(raw.Weight),
        PrefixWeight = raw.PrefixWeight + pick.WeightShift
      };
      TranscriptFoldFacts? fold = (raw.Entry.Kind is not (TranscriptEntryKind.User or TranscriptEntryKind.Compaction)
          || raw.Entry.Kind == TranscriptEntryKind.User && pick.Work is not null)
          && row.NullableLong("first_entry_ordinal") is long foldFirst
          ? new(foldFirst, row.Long("answer_entry_ordinal"), row.NullableLong("working_ms")) : null;
      return (Position: projected, RawWeight: raw.Weight, Fold: fold);
    }, ("$session", state.SessionId), ("$revision", state.HistoryRevision), ("$ranges", RawRanges(selected)));

    TranscriptHistoryPage page = history.ReadSelected(transaction, state.SessionId, state.HistoryRevision, ordinals,
        first > 0, first + count < state.EntryCount);
    if (positions.Count != count || page.Entries.Count != count)
      throw new InvalidOperationException("Folded transcript positions do not match history.");
    var entries = new Row[count];
    for (int offset = 0; offset < count; offset++) {
      TranscriptPosition position = positions[offset].Position;
      TranscriptEntryDescriptor descriptor = page.Entries[offset];
      if (position.Entry != descriptor.Entry)
        throw new InvalidOperationException("Folded transcript positions do not match history order.");
      entries[offset] = new(descriptor, position, selected[offset].Work, ordinals[offset],
          positions[offset].RawWeight, positions[offset].Fold);
    }
    return new(state, entries[(int)(target - first)].Position, entries, page.HasBefore, page.HasAfter, page.Settlements);
  }

  private long SeekWeight(SqliteTransaction transaction, TranscriptPositionState state, TranscriptFoldIndex index,
      OpenTranscriptFolds openings, double fraction) {
    double scaled = fraction * state.TotalWeight;
    long weight = scaled >= long.MaxValue ? state.TotalWeight - 1 : Math.Min((long)scaled, state.TotalWeight - 1);
    OpenTranscriptFolds.Opening? open = openings.ThroughProjectedWeight(weight);
    long rawWeight;
    Fold? fold;
    if (open is not null && weight < open.EndWeight) {
      fold = open.Fold;
      rawWeight = fold.RawWeight + Math.Max(0, weight - open.FirstWeight - (fold.Primary ? HeaderWeight : 0));
    } else {
      long closedWeight = weight - (open?.WeightAddedThrough ?? 0);
      fold = index.ThroughClosedWeight(closedWeight);
      rawWeight = fold switch {
        null => closedWeight,
        _ when fold.Primary && closedWeight - fold.ClosedWeight < HeaderWeight => fold.RawWeight,
        _ => closedWeight + fold.WeightRemovedThrough
      };
    }
    long rank = database.Scalar<long>(transaction, RawRankAtWeightSql,
        ("$session", state.SessionId), ("$revision", state.HistoryRevision), ("$offset", rawWeight));
    return ProjectRank(rank, fold, index, openings);
  }

  private static long ProjectRank(long rawRank, Fold? fold, TranscriptFoldIndex index, OpenTranscriptFolds openings) {
    if (fold is null)
      return rawRank;
    OpenTranscriptFolds.Opening? open = openings.ThroughRawRank(rawRank);
    long added = open?.RankAddedThrough ?? 0;
    if (rawRank >= fold.RawEndRank)
      return rawRank - fold.RankRemovedThrough + added;
    if (open?.Fold.SpanOrdinal == fold.SpanOrdinal)
      return open.FirstRank + rawRank - fold.RawRank;
    if (!fold.Primary) {
      Fold primary = index.Last(fold.GroupOrdinal);
      return ProjectRank(primary.RawRank, primary, index, openings);
    }
    return fold.ClosedRank + added;
  }

  private static PageRow[] SelectPage(TranscriptFoldIndex index, OpenTranscriptFolds openings, long first, int count) {
    // Several closed spans can share a coordinate. Seek only the predecessors for this page's
    // closed coordinates, and batch those indexed lookups instead of ranging over every span.
    var ranks = new List<long>(count);
    var openAt = new OpenTranscriptFolds.Opening?[count];
    for (int offset = 0; offset < count; offset++) {
      long projected = first + offset;
      OpenTranscriptFolds.Opening? opening = openAt[offset] = openings.ThroughProjectedRank(projected);
      if (opening is null || projected >= opening.EndRank)
        ranks.Add(projected - (opening?.RankAddedThrough ?? 0));
    }
    var closed = index.AtClosedRanks(ranks);
    var rows = new PageRow[count];
    for (int offset = 0; offset < count; offset++) {
      long projected = first + offset;
      OpenTranscriptFolds.Opening? open = openAt[offset];
      Fold? fold;
      long rawRank;
      if (open is not null && projected < open.EndRank) {
        fold = open.Fold;
        rawRank = fold.RawRank + projected - open.FirstRank;
      } else {
        long closedRank = projected - (open?.RankAddedThrough ?? 0);
        fold = closed.GetValueOrDefault(closedRank);
        rawRank = closedRank + (fold switch {
          null => 0,
          _ when fold.Primary && closedRank == fold.ClosedRank => fold.RankRemovedBefore,
          _ => fold.RankRemovedThrough
        });
      }
      open = openings.ThroughRawRank(rawRank);
      long weightAdded = open?.WeightAddedThrough ?? 0;
      if (fold is null || rawRank >= fold.RawEndRank) {
        rows[offset] = new(rawRank, weightAdded - (fold?.WeightRemovedThrough ?? 0), null, false);
        continue;
      }
      bool isFirst = fold.Primary && rawRank == fold.RawRank;
      bool isOpen = open?.Fold.SpanOrdinal == fold.SpanOrdinal;
      long shift = isOpen ? open!.WeightAddedBefore : weightAdded;
      if (isOpen && fold.Primary && !isFirst)
        shift += HeaderWeight;
      rows[offset] = new(rawRank, shift - fold.WeightRemovedBefore,
          new(fold.FirstEntry.ExecutionId, fold.FirstEntry, isFirst, fold.WorkingMs), isOpen);
    }
    return rows;
  }

  // Batch contiguous raw ranges in a single query. A collapsed span contributes only its
  // opener; its hidden raw rows are skipped, not fetched or used to describe the page.
  private static string RawRanges(PageRow[] rows) {
    var ranges = new List<long[]>();
    foreach (long rank in rows.Select(row => row.RawRank)) {
      if (ranges.Count > 0 && ranges[^1][1] + 1 == rank)
        ranges[^1][1] = rank;
      else
        ranges.Add([rank, rank]);
    }
    return JsonSerializer.Serialize(ranges);
  }

  internal readonly record struct Row(TranscriptEntryDescriptor Descriptor, TranscriptPosition Position,
      TranscriptWork? Work, long Ordinal, long RawWeight, TranscriptFoldFacts? Fold);
  internal sealed record Window(TranscriptPositionState State, TranscriptPosition? Target, IReadOnlyList<Row> Rows,
      bool HasBefore, bool HasAfter, IReadOnlyList<SessionExecutionResult> Settlements);

  private readonly record struct PageRow(long RawRank, long WeightShift, TranscriptWork? Work, bool Open) {
    internal long Weight(long rawWeight) {
      if (Work?.First != true)
        return rawWeight;
      return Open ? rawWeight + HeaderWeight : HeaderWeight;
    }
  }
}
