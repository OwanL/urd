using Microsoft.Data.Sqlite;
using Urd.Core.Sessions;

namespace Urd.Core.Storage;

// The baseline assumes every fold is closed. Open folds are applied separately by readers.
internal static class TranscriptFoldPositions {
  internal const string LegacySchema = """
    CREATE TABLE transcript_fold_positions (
        first_entry_ordinal INTEGER PRIMARY KEY REFERENCES transcript_folds(first_entry_ordinal) ON DELETE CASCADE,
        session_id TEXT NOT NULL,
        history_revision INTEGER NOT NULL CHECK (history_revision >= 0),
        closed_rank INTEGER NOT NULL CHECK (closed_rank >= 0),
        closed_weight INTEGER NOT NULL CHECK (closed_weight >= 0),
        rank_reduction INTEGER NOT NULL CHECK (rank_reduction >= 0),
        weight_reduction INTEGER NOT NULL CHECK (weight_reduction >= 0)
    ) STRICT;
    CREATE INDEX transcript_fold_positions_rank ON transcript_fold_positions(session_id, history_revision, closed_rank);
    CREATE INDEX transcript_fold_positions_weight ON transcript_fold_positions(session_id, history_revision, closed_weight);
    """;

  internal const string LegacyBackfill = """
    INSERT INTO transcript_fold_positions (first_entry_ordinal, session_id, history_revision,
        closed_rank, closed_weight, rank_reduction, weight_reduction)
    SELECT first_entry_ordinal, session_id, history_revision,
        raw_rank - coalesce(sum(rank_reduction) OVER fold_order, 0),
        raw_weight - coalesce(sum(weight_reduction) OVER fold_order, 0), rank_reduction, weight_reduction
    FROM (
        SELECT f.first_entry_ordinal, f.session_id, f.history_revision,
            start.rank AS raw_rank, start.prefix_weight AS raw_weight,
            answer.rank - start.rank - 1 AS rank_reduction,
            answer.prefix_weight - start.prefix_weight - 256 AS weight_reduction
        FROM transcript_folds f
        LEFT JOIN transcript_positions start ON start.entry_ordinal = f.first_entry_ordinal
        LEFT JOIN transcript_positions answer ON answer.entry_ordinal = f.answer_entry_ordinal
    )
    WINDOW fold_order AS (PARTITION BY session_id, history_revision ORDER BY first_entry_ordinal
        ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING);
    """;

  internal const string Schema = """
    CREATE TABLE transcript_fold_positions (
        first_entry_ordinal INTEGER PRIMARY KEY REFERENCES execution_messages(ordinal) ON DELETE CASCADE,
        end_entry_ordinal INTEGER NOT NULL REFERENCES execution_messages(ordinal) ON DELETE CASCADE,
        fold_first_entry_ordinal INTEGER NOT NULL REFERENCES transcript_folds(first_entry_ordinal) ON DELETE CASCADE,
        session_id TEXT NOT NULL,
        history_revision INTEGER NOT NULL CHECK (history_revision >= 0),
        closed_rank INTEGER NOT NULL CHECK (closed_rank >= 0),
        closed_weight INTEGER NOT NULL CHECK (closed_weight >= 0),
        rank_reduction INTEGER NOT NULL CHECK (rank_reduction >= 0),
        weight_reduction INTEGER NOT NULL CHECK (weight_reduction >= 0),
        CHECK (fold_first_entry_ordinal <= first_entry_ordinal AND first_entry_ordinal < end_entry_ordinal)
    ) STRICT;
    CREATE INDEX transcript_fold_positions_rank ON transcript_fold_positions(session_id, history_revision, closed_rank);
    CREATE INDEX transcript_fold_positions_weight ON transcript_fold_positions(session_id, history_revision, closed_weight);
    CREATE INDEX transcript_fold_positions_history_order
        ON transcript_fold_positions(session_id, history_revision, first_entry_ordinal);
    CREATE INDEX transcript_fold_positions_group ON transcript_fold_positions(fold_first_entry_ordinal);
    """;

  private static readonly string IsAgentQuestion = $"""
    m.role = {(int)TranscriptEntryKind.User} AND EXISTS (
        SELECT 1 FROM execution_inputs i WHERE i.session_id = m.session_id
            AND i.input_id = m.input_id AND i.run_id = m.run_id
            AND i.provenance = {(int)InputProvenance.AgentQuestion})
    """;
  internal static readonly string LegacyDisjointBackfill = Build("1", includeQuestions: false);
  private static readonly string AffectedSessions = $"""
    SELECT DISTINCT f.session_id FROM transcript_folds f
    JOIN sessions s ON s.session_id = f.session_id AND s.history_revision = f.history_revision
    JOIN execution_messages m ON m.session_id = f.session_id AND m.history_revision = f.history_revision
        AND m.run_id = f.run_id AND m.ordinal > f.first_entry_ordinal AND m.ordinal < f.answer_entry_ordinal
    WHERE {IsAgentQuestion}
    """;
  internal static readonly string ReindexQuestions = $"""
    DELETE FROM transcript_fold_positions WHERE session_id IN ({AffectedSessions});
    {Build($"f.session_id IN ({AffectedSessions})")}
    UPDATE sessions SET position_version = position_version + 1
    WHERE session_id IN ({AffectedSessions});
    """;
  private static readonly string Append = Build("f.session_id = $session AND f.run_id = $run", append: true);
  private static readonly string BySession = Build("f.session_id = $session");

  private const string Predecessor = """
    SELECT raw.rank - p.closed_rank + p.rank_reduction AS rank,
        raw.prefix_weight - p.closed_weight + p.weight_reduction AS weight
    FROM selected f CROSS JOIN transcript_fold_positions p
    CROSS JOIN transcript_positions raw ON raw.entry_ordinal = p.first_entry_ordinal
    WHERE p.session_id = f.session_id AND p.history_revision = f.history_revision
        AND p.first_entry_ordinal < f.first_entry_ordinal
    ORDER BY p.first_entry_ordinal DESC LIMIT 1
    """;

  // Visible rows separate disjoint spans. Only the first span reserves a disclosure in the closed layout.
  private static string Build(string scope, bool append = false, bool includeQuestions = true) => $"""
    WITH selected AS (
        SELECT f.* FROM transcript_folds f WHERE {scope}
    ), activity AS (
        SELECT f.first_entry_ordinal AS fold_first, f.session_id, f.history_revision, m.ordinal,
            CASE WHEN m.ordinal < f.answer_entry_ordinal AND m.run_id = f.run_id
                AND (m.role IN ({(int)TranscriptEntryKind.Text}, {(int)TranscriptEntryKind.Tool},
                    {(int)TranscriptEntryKind.ToolCompletion})
                    {(includeQuestions ? $"OR ({IsAgentQuestion})" : "")}) THEN 0 ELSE 1 END AS visible
        FROM selected f CROSS JOIN execution_messages m ON m.session_id = f.session_id
            AND m.history_revision = f.history_revision AND m.ordinal BETWEEN f.first_entry_ordinal AND f.answer_entry_ordinal
    ), edges AS (
        SELECT *, lag(visible, 1, 1) OVER ordered AS previous_visible,
            min(CASE WHEN visible = 1 THEN ordinal END) OVER tail AS span_end
        FROM activity
        WINDOW ordered AS (PARTITION BY fold_first ORDER BY ordinal),
            tail AS (ordered ROWS BETWEEN CURRENT ROW AND UNBOUNDED FOLLOWING)
    ), spans AS (
        SELECT e.*, start.rank AS raw_rank, start.prefix_weight AS raw_weight,
            finish.rank - start.rank - (e.ordinal = e.fold_first) AS rank_reduction,
            finish.prefix_weight - start.prefix_weight -
                CASE WHEN e.ordinal = e.fold_first THEN {TranscriptFoldIndex.HeaderWeight} ELSE 0 END AS weight_reduction
        FROM edges e
        LEFT JOIN transcript_positions start ON start.entry_ordinal = e.ordinal
        LEFT JOIN transcript_positions finish ON finish.entry_ordinal = e.span_end
        WHERE e.visible = 0 AND e.previous_visible = 1
    ), prior AS ({(append ? Predecessor : "SELECT 0 AS rank, 0 AS weight")})
    INSERT INTO transcript_fold_positions (first_entry_ordinal, end_entry_ordinal, fold_first_entry_ordinal,
        session_id, history_revision, closed_rank, closed_weight, rank_reduction, weight_reduction)
    SELECT ordinal, span_end, fold_first, session_id, history_revision,
        raw_rank - coalesce((SELECT rank FROM prior), 0) - coalesce(sum(rank_reduction) OVER span_order, 0),
        raw_weight - coalesce((SELECT weight FROM prior), 0) - coalesce(sum(weight_reduction) OVER span_order, 0),
        rank_reduction, weight_reduction
    FROM spans
    WINDOW span_order AS (PARTITION BY session_id, history_revision ORDER BY ordinal
        ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING);
    """;

  internal static void Rebuild(Database database, SqliteTransaction transaction, Guid sessionId) {
    database.Execute(transaction, "DELETE FROM transcript_fold_positions WHERE session_id = $session;",
        ("$session", sessionId));
    database.Execute(transaction, BySession, ("$session", sessionId));
  }

  internal static void RebuildAffected(Database database, SqliteTransaction transaction, Guid sessionId,
      long revision, long firstChangedOrdinal) {
    bool affected = database.Scalar<bool>(transaction, """
      SELECT EXISTS (SELECT 1 FROM transcript_folds
          WHERE session_id = $session AND history_revision = $revision AND answer_entry_ordinal >= $ordinal);
      """, ("$session", sessionId), ("$revision", revision), ("$ordinal", firstChangedOrdinal));
    if (affected)
      Rebuild(database, transaction, sessionId);
  }

  internal static void Record(Database database, SqliteTransaction transaction, Guid sessionId, Guid runId) {
    // Normally this run's spans append to the baseline. An insertion before any indexed
    // span changes the successor coordinates, so rebuild only this session in that case.
    bool hasSuccessor = database.Scalar<bool>(transaction, """
      SELECT EXISTS (SELECT 1 FROM transcript_folds f JOIN transcript_fold_positions later
          ON later.session_id = f.session_id AND later.history_revision = f.history_revision
          AND later.first_entry_ordinal > f.first_entry_ordinal
          WHERE f.session_id = $session AND f.run_id = $run);
      """, ("$session", sessionId), ("$run", runId));
    if (hasSuccessor)
      Rebuild(database, transaction, sessionId);
    else
      database.Execute(transaction, Append, ("$session", sessionId), ("$run", runId));
  }
}
