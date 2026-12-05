using System.Text.Json;
using Microsoft.Data.Sqlite;
using Urd.Core.Sessions;

namespace Urd.Core.Storage;

// The durable index describes the all-closed history. Raw coordinates come from the first
// work row, so subtracting the closed coordinates gives the reductions before this fold.
internal sealed class TranscriptFoldIndex(Database database, SqliteTransaction transaction, TranscriptPositionState state) {
  internal const int HeaderWeight = 256;

  private const string Columns = """
    SELECT p.first_entry_ordinal AS span_ordinal, p.fold_first_entry_ordinal, p.closed_rank, p.closed_weight, p.rank_reduction, p.weight_reduction,
        ending.rank AS raw_end_rank,
        raw.rank AS raw_rank, raw.prefix_weight AS raw_weight, f.run_id, first.message_id, first.role, r.working_ms
    """;
  private const string ByPosition = """
    FROM transcript_fold_positions p CROSS JOIN transcript_folds f ON f.first_entry_ordinal = p.fold_first_entry_ordinal
    """;
  private const string Metadata = """
    CROSS JOIN transcript_positions raw ON raw.entry_ordinal = p.first_entry_ordinal
    CROSS JOIN transcript_positions ending ON ending.entry_ordinal = p.end_entry_ordinal
    CROSS JOIN execution_messages first ON first.ordinal = f.first_entry_ordinal
    CROSS JOIN execution_runs r ON r.run_id = f.run_id
    """;

  internal const string ByOrdinalSql = $"""
    {Columns}
    {ByPosition}
    {Metadata}
    WHERE p.first_entry_ordinal = $ordinal;
    """;
  internal const string AtClosedRanksSql = $"""
    {Columns}, wanted.value AS coordinate
    FROM json_each($coordinates) wanted
    CROSS JOIN transcript_fold_positions p ON p.first_entry_ordinal = (
        SELECT candidate.first_entry_ordinal FROM transcript_fold_positions candidate
        WHERE candidate.session_id = $session AND candidate.history_revision = $revision
            AND candidate.closed_rank <= wanted.value
        ORDER BY candidate.closed_rank DESC, candidate.first_entry_ordinal DESC LIMIT 1)
    CROSS JOIN transcript_folds f ON f.first_entry_ordinal = p.fold_first_entry_ordinal
    {Metadata};
    """;
  internal const string ThroughClosedWeightSql = $"""
    {Columns}
    {ByPosition}
    {Metadata}
    WHERE p.session_id = $session AND p.history_revision = $revision AND p.closed_weight <= $coordinate
    ORDER BY p.closed_weight DESC, p.first_entry_ordinal DESC LIMIT 1;
    """;
  internal const string ThroughRawRankSql = $"""
    {Columns}
    {ByPosition}
    {Metadata}
    WHERE p.session_id = $session AND p.history_revision = $revision AND p.first_entry_ordinal <= (
        SELECT entry_ordinal FROM transcript_positions
        WHERE session_id = $session AND history_revision = $revision AND rank = $coordinate)
    ORDER BY p.first_entry_ordinal DESC LIMIT 1;
    """;
  internal const string OpenSql = $"""
    {Columns}
    FROM json_each($open_work) choice
    CROSS JOIN transcript_folds f ON f.run_id = choice.value AND f.session_id = $session AND f.history_revision = $revision
    CROSS JOIN transcript_fold_positions p ON p.fold_first_entry_ordinal = f.first_entry_ordinal
    {Metadata}
    ORDER BY p.closed_rank, p.first_entry_ordinal;
    """;

  internal Fold Last(long ordinal) => database.QuerySingleOrDefault(transaction, ByOrdinalSql, ReadFold, ("$ordinal", ordinal))
      ?? throw new InvalidOperationException("Folded transcript positions do not match history.");

  internal Dictionary<long, Fold> AtClosedRanks(List<long> ranks) => ranks.Count == 0 ? [] :
      database.Query(transaction, AtClosedRanksSql, row => (Coordinate: row.Long("coordinate"), Fold: ReadFold(row)),
          ("$session", state.SessionId), ("$revision", state.HistoryRevision),
          ("$coordinates", JsonSerializer.Serialize(ranks))).ToDictionary(row => row.Coordinate, row => row.Fold);
  internal Fold? ThroughClosedWeight(long weight) => Seek(ThroughClosedWeightSql, weight);
  internal Fold? ThroughRawRank(long rank) => Seek(ThroughRawRankSql, rank);

  // Drive the unique run-id lookup from the provided choices, not from the session's folds.
  internal List<Fold> Open(IReadOnlySet<Guid> choices) => choices.Count == 0 ? [] :
      database.Query(transaction, OpenSql, ReadFold, ("$session", state.SessionId), ("$revision", state.HistoryRevision),
          ("$open_work", JsonSerializer.Serialize(choices)));

  private Fold? Seek(string sql, long coordinate) => database.QuerySingleOrDefault(transaction, sql, ReadFold,
      ("$session", state.SessionId), ("$revision", state.HistoryRevision), ("$coordinate", coordinate));

  private Fold ReadFold(SqliteDataReader row) => new(
      new(row.Guid("run_id"), row.Guid("message_id"), (TranscriptEntryKind)row.Int("role"), state.HistoryRevision),
      row.NullableLong("working_ms"), row.Long("span_ordinal"), row.Long("fold_first_entry_ordinal"),
      row.Long("raw_end_rank"), row.Long("raw_rank"), row.Long("raw_weight"), row.Long("closed_rank"),
      row.Long("closed_weight"), row.Long("rank_reduction"), row.Long("weight_reduction"));

  internal sealed record Fold(TranscriptEntryRef FirstEntry, long? WorkingMs, long SpanOrdinal, long GroupOrdinal,
      long RawEndRank, long RawRank, long RawWeight,
      long ClosedRank, long ClosedWeight, long RankReduction, long WeightReduction) {
    internal bool Primary => SpanOrdinal == GroupOrdinal;
    internal long RankRemovedBefore => RawRank - ClosedRank;
    internal long RankRemovedThrough => RankRemovedBefore + RankReduction;
    internal long WeightRemovedBefore => RawWeight - ClosedWeight;
    internal long WeightRemovedThrough => WeightRemovedBefore + WeightReduction;
  }
}
