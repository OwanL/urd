using Microsoft.Data.Sqlite;

namespace Urd.Core.Storage;

// The baseline assumes every fold is closed. Open folds are applied separately by readers.
internal static class TranscriptFoldPositions {
  internal const string Schema = """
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

  internal static readonly string Backfill = Build("1");

  private static string Build(string scope) => $"""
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
        WHERE {scope}
    )
    WINDOW fold_order AS (PARTITION BY session_id, history_revision ORDER BY first_entry_ordinal
        ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING);
    """;

  internal static void Rebuild(Database database, SqliteTransaction transaction, Guid sessionId) {
    database.Execute(transaction, "DELETE FROM transcript_fold_positions WHERE session_id = $session;",
        ("$session", sessionId));
    database.Execute(transaction, Build("f.session_id = $session"), ("$session", sessionId));
  }

  internal static void RebuildAffected(Database database, SqliteTransaction transaction, Guid sessionId,
      long revision, long firstChangedOrdinal) {
    // Folds are disjoint and ordered by their bounds. If the last surviving fold ends before
    // the rebuilt raw suffix, every surviving baseline coordinate is still valid.
    bool affected = database.Scalar<bool>(transaction, """
      SELECT coalesce((SELECT answer_entry_ordinal >= $ordinal FROM transcript_folds
          WHERE session_id = $session AND history_revision = $revision
          ORDER BY first_entry_ordinal DESC LIMIT 1), 0);
      """, ("$session", sessionId), ("$revision", revision), ("$ordinal", firstChangedOrdinal));
    if (affected)
      Rebuild(database, transaction, sessionId);
  }

  internal static void Record(Database database, SqliteTransaction transaction, Guid sessionId, Guid runId) {
    // In normal settlement the new fold is last. A late settlement can insert in the middle;
    // rebuild that session instead of leaving subsequent baseline coordinates stale.
    bool hasSuccessor = database.Scalar<bool>(transaction, """
      SELECT EXISTS (SELECT 1 FROM transcript_folds f JOIN transcript_folds later
          ON later.session_id = f.session_id AND later.history_revision = f.history_revision
          AND later.first_entry_ordinal > f.first_entry_ordinal
          WHERE f.session_id = $session AND f.run_id = $run);
      """, ("$session", sessionId), ("$run", runId));
    if (hasSuccessor) {
      Rebuild(database, transaction, sessionId);
      return;
    }

    database.Execute(transaction, """
      INSERT INTO transcript_fold_positions (first_entry_ordinal, session_id, history_revision,
          closed_rank, closed_weight, rank_reduction, weight_reduction)
      SELECT f.first_entry_ordinal, f.session_id, f.history_revision,
          start.rank - CASE WHEN earlier.first_entry_ordinal IS NULL THEN 0
              ELSE previous_start.rank - previous.closed_rank + previous.rank_reduction END,
          start.prefix_weight - CASE WHEN earlier.first_entry_ordinal IS NULL THEN 0
              ELSE previous_start.prefix_weight - previous.closed_weight + previous.weight_reduction END,
          answer.rank - start.rank - 1, answer.prefix_weight - start.prefix_weight - 256
      FROM transcript_folds f
      LEFT JOIN transcript_positions start ON start.entry_ordinal = f.first_entry_ordinal
      LEFT JOIN transcript_positions answer ON answer.entry_ordinal = f.answer_entry_ordinal
      LEFT JOIN transcript_folds earlier ON earlier.first_entry_ordinal = (
          SELECT candidate.first_entry_ordinal FROM transcript_folds candidate
          WHERE candidate.session_id = f.session_id AND candidate.history_revision = f.history_revision
              AND candidate.first_entry_ordinal < f.first_entry_ordinal
          ORDER BY candidate.first_entry_ordinal DESC LIMIT 1)
      LEFT JOIN transcript_fold_positions previous ON previous.first_entry_ordinal = earlier.first_entry_ordinal
      LEFT JOIN transcript_positions previous_start ON previous_start.entry_ordinal = earlier.first_entry_ordinal
      WHERE f.session_id = $session AND f.run_id = $run;
      """, ("$session", sessionId), ("$run", runId));
  }
}
