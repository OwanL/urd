using Microsoft.Data.Sqlite;
using Urd.Core.Execution;
using Urd.Core.Sessions;

namespace Urd.Core.Storage;

// One disclosure per run, from the first assistant activity to the final reply.
// The position index splits this interval around rows that must stay visible.
internal static class TranscriptFoldStorage {
  internal const string Schema = """
    CREATE TABLE transcript_folds (
        first_entry_ordinal INTEGER PRIMARY KEY REFERENCES execution_messages(ordinal) ON DELETE CASCADE,
        answer_entry_ordinal INTEGER NOT NULL UNIQUE REFERENCES execution_messages(ordinal) ON DELETE CASCADE,
        session_id TEXT NOT NULL,
        history_revision INTEGER NOT NULL CHECK (history_revision >= 0),
        run_id TEXT NOT NULL UNIQUE,
        FOREIGN KEY (session_id, run_id) REFERENCES execution_runs(session_id, run_id) ON DELETE CASCADE,
        CHECK (first_entry_ordinal < answer_entry_ordinal)
    ) STRICT;
    CREATE INDEX transcript_folds_history_order ON transcript_folds(session_id, history_revision, first_entry_ordinal);
    """;

  internal const string IndexByAnswer = """
    DROP INDEX transcript_folds_history_order;
    CREATE INDEX transcript_folds_history_order ON transcript_folds(session_id, history_revision, answer_entry_ordinal);
    """;

  internal static readonly string Backfill = Insert("1") + InvalidateLayout;

  private const string InvalidateLayout = """
    UPDATE sessions SET position_version = position_version + 1
    WHERE EXISTS (SELECT 1 FROM transcript_folds f WHERE f.session_id = sessions.session_id
        AND f.history_revision = sessions.history_revision);
    """;

  private static readonly string Record = Insert("r.run_id = $run AND r.session_id = $session");

  internal static void RecordSettlement(Database database, SqliteTransaction transaction, Guid sessionId, Guid runId) {
    if (database.Execute(transaction, Record, ("$session", sessionId), ("$run", runId)) != 0) {
      TranscriptFoldPositions.Record(database, transaction, sessionId, runId);
      database.Execute(transaction, "UPDATE sessions SET position_version = position_version + 1 WHERE session_id = $session;",
          ("$session", sessionId));
    }
  }

  private static string Insert(string scope) => Answers(scope) + $"""
    , first_activity AS (
        SELECT a.*, (SELECT m.ordinal FROM execution_messages m
            WHERE m.run_id = a.run_id AND m.session_id = a.session_id AND m.history_revision = a.history_revision
                AND m.ordinal < a.answer_ordinal
                AND m.role IN ({(int)TranscriptEntryKind.Text}, {(int)TranscriptEntryKind.Tool},
                    {(int)TranscriptEntryKind.ToolCompletion})
            ORDER BY m.ordinal LIMIT 1) AS first_ordinal
        FROM answers a
    )
    INSERT INTO transcript_folds (session_id, history_revision, run_id, first_entry_ordinal, answer_entry_ordinal)
    SELECT session_id, history_revision, run_id, first_ordinal, answer_ordinal
    FROM first_activity WHERE first_ordinal IS NOT NULL;
    """;

  private static string Answers(string scope, bool requireTools = false) => $"""
    WITH answers AS (
        SELECT r.session_id, r.history_revision, r.run_id, answer.ordinal AS answer_ordinal
        FROM execution_runs r JOIN sessions s ON s.session_id = r.session_id AND s.history_revision = r.history_revision
        JOIN execution_requests q ON q.request_id = (SELECT last.request_id FROM execution_requests last
            WHERE last.run_id = r.run_id ORDER BY last.request_index DESC LIMIT 1)
        JOIN execution_messages answer ON answer.run_id = r.run_id AND answer.role = {(int)TranscriptEntryKind.Text}
            AND answer.message_id = q.response_id AND answer.request_id = q.request_id
            AND answer.session_id = r.session_id AND answer.history_revision = r.history_revision
        WHERE {scope} AND r.outcome = {(int)ExecutionOutcome.Completed}
            AND r.stopping = 0 AND r.queued_after_compaction IS NULL AND r.kind <> {(int)ExecutionRunKind.Compaction}
            AND q.attempt = 2 AND q.outcome = {(int)ExecutionOutcome.Completed} AND q.response_final = 1
            AND answer.end_chunk_index = q.next_chunk_index AND answer.end_chunk_index > answer.first_chunk_index
            {(requireTools ? "AND EXISTS (SELECT 1 FROM execution_tools t WHERE t.run_id = r.run_id)" : "")}
            AND NOT EXISTS (SELECT 1 FROM execution_tools t WHERE t.run_id = r.run_id
                AND (t.outcome IS NULL OR t.result_json IS NULL))
            AND NOT EXISTS (SELECT 1 FROM execution_requests earlier WHERE earlier.run_id = r.run_id
                AND earlier.outcome IS NOT {(int)ExecutionOutcome.Completed})
            AND NOT EXISTS (SELECT 1 FROM execution_tools t WHERE t.request_id = q.request_id)
            AND NOT EXISTS (SELECT 1 FROM execution_messages m WHERE m.request_id = q.request_id
                AND (m.role = {(int)TranscriptEntryKind.Tool}
                    OR (m.role = {(int)TranscriptEntryKind.Text} AND m.ordinal < answer.ordinal)))
            -- A final marker or a whitespace-only response is not a visible answer.
            AND EXISTS (SELECT 1 FROM execution_output bytes WHERE bytes.request_id = q.request_id
                AND bytes.chunk_index >= answer.first_chunk_index AND bytes.chunk_index < answer.end_chunk_index
                AND trim(CAST(bytes.text_utf8 AS TEXT), char(9, 10, 11, 12, 13, 32, 133, 160, 5760,
                    8192, 8193, 8194, 8195, 8196, 8197, 8198, 8199, 8200, 8201, 8202,
                    8232, 8233, 8239, 8287, 12288)) <> '')
    )
    """;

  private static readonly string LegacySuffixes = $"""
    , suffixes AS (
        SELECT a.*, coalesce((SELECT boundary.ordinal FROM execution_messages boundary
            WHERE boundary.session_id = a.session_id AND boundary.history_revision = a.history_revision
                AND boundary.ordinal < a.answer_ordinal
                AND (boundary.run_id <> a.run_id
                    OR boundary.role IN ({(int)TranscriptEntryKind.User}, {(int)TranscriptEntryKind.Compaction})
                    OR (boundary.role IN ({(int)TranscriptEntryKind.Tool}, {(int)TranscriptEntryKind.ToolCompletion})
                        AND (boundary.tool_name IS NULL OR boundary.tool_name IN ('ask_user', 'ask_agent', 'answer_agent', 'subagent'))))
            ORDER BY boundary.ordinal DESC LIMIT 1), 0) AS boundary_ordinal
        FROM answers a
    )
    INSERT INTO transcript_folds (session_id, history_revision, run_id, first_entry_ordinal, answer_entry_ordinal)
    SELECT a.session_id, a.history_revision, a.run_id, (
        SELECT first.ordinal FROM execution_messages first
        WHERE first.session_id = a.session_id AND first.history_revision = a.history_revision
            AND first.ordinal > a.boundary_ordinal AND first.ordinal < a.answer_ordinal
        ORDER BY first.ordinal LIMIT 1), a.answer_ordinal
    FROM suffixes a
    WHERE EXISTS (SELECT 1 FROM execution_messages tool
        WHERE tool.session_id = a.session_id AND tool.history_revision = a.history_revision
            AND tool.ordinal > a.boundary_ordinal AND tool.ordinal < a.answer_ordinal
            AND tool.role IN ({(int)TranscriptEntryKind.Tool}, {(int)TranscriptEntryKind.ToolCompletion}));
    """;

  internal static readonly string LegacyBackfill = Answers("1", requireTools: true) + LegacySuffixes + InvalidateLayout;
}
