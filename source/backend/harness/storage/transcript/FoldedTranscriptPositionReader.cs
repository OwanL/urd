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
    SELECT first_entry_ordinal FROM transcript_folds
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
        ? ProjectRank(exact.Rank, index.ThroughRawRank(exact.Rank), openings)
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
      TranscriptFoldFacts? fold = row.NullableLong("first_entry_ordinal") is long foldFirst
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
      rawWeight = fold.RawWeight + Math.Max(0, weight - open.FirstWeight - HeaderWeight);
    } else {
      long closedWeight = weight - (open?.WeightAddedThrough ?? 0);
      fold = index.ThroughClosedWeight(closedWeight);
      rawWeight = fold switch {
        null => closedWeight,
        _ when closedWeight - fold.ClosedWeight < HeaderWeight => fold.RawWeight,
        _ => closedWeight + fold.WeightRemovedThrough
      };
    }
    long rank = database.Scalar<long>(transaction, RawRankAtWeightSql,
        ("$session", state.SessionId), ("$revision", state.HistoryRevision), ("$offset", rawWeight));
    return ProjectRank(rank, fold, openings);
  }

  private static long ProjectRank(long rawRank, Fold? fold, OpenTranscriptFolds openings) {
    if (fold is null)
      return rawRank;
    OpenTranscriptFolds.Opening? open = openings.ThroughClosedRank(fold.ClosedRank);
    long added = open?.RankAddedThrough ?? 0;
    if (rawRank >= fold.RawEndRank)
      return rawRank - fold.RankRemovedThrough + added;
    return open is not null && open.Fold.ClosedRank == fold.ClosedRank
        ? open.FirstRank + (rawRank - fold.RawRank)
        : fold.ClosedRank + added;
  }

  private static (long ClosedRank, long RawRank, Fold? Fold) PageStart(TranscriptFoldIndex index,
      OpenTranscriptFolds openings, long first) {
    OpenTranscriptFolds.Opening? open = openings.ThroughProjectedRank(first);
    if (open is not null && first < open.EndRank)
      return (open.Fold.ClosedRank, open.Fold.RawRank + (first - open.FirstRank), open.Fold);

    long closedRank = first - (open?.RankAddedThrough ?? 0);
    Fold? fold = index.ThroughClosedRank(closedRank);
    long rawRank = closedRank + (fold switch {
      null => 0,
      _ when closedRank == fold.ClosedRank => fold.RankRemovedBefore,
      _ => fold.RankRemovedThrough
    });
    return (closedRank, rawRank, fold);
  }

  private static PageRow[] SelectPage(TranscriptFoldIndex index, OpenTranscriptFolds openings, long first, int count) {
    (long closedRank, long rawRank, Fold? fold) = PageStart(index, openings, first);
    // A projected page can never span more closed coordinates than its length. Include
    // the predecessor separately, so the range only visits folds near the requested page.
    List<Fold> nearby = index.Page(fold?.ClosedRank ?? -1, closedRank + count - 1);
    var rows = new PageRow[count];
    int next = 0;
    OpenTranscriptFolds.Opening? open = fold is null ? null : openings.ThroughClosedRank(fold.ClosedRank);
    for (int offset = 0; offset < rows.Length; offset++, rawRank++) {
      if (next < nearby.Count && rawRank == nearby[next].RawRank) {
        fold = nearby[next++];
        open = openings.ThroughClosedRank(fold.ClosedRank);
      }
      long weightAdded = open?.WeightAddedThrough ?? 0;
      if (fold is null || rawRank >= fold.RawEndRank) {
        rows[offset] = new(rawRank, weightAdded - (fold?.WeightRemovedThrough ?? 0), null, false);
        continue;
      }
      bool isFirst = rawRank == fold.RawRank;
      bool isOpen = open is not null && open.Fold.ClosedRank == fold.ClosedRank;
      long shift = isOpen ? open!.WeightAddedBefore : weightAdded;
      if (isOpen && !isFirst)
        shift += HeaderWeight;
      rows[offset] = new(rawRank, shift - fold.WeightRemovedBefore,
          new(fold.FirstEntry.ExecutionId, fold.FirstEntry, isFirst, fold.WorkingMs), isOpen);
      if (!isOpen)
        rawRank = fold.RawEndRank - 1;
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
