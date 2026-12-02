using Urd.Core.Sessions;

namespace Urd.Backend.Tests.Support;

// Reads durable fold identities and their run's known working duration.
internal static class StoredTranscriptFolds {
  internal static List<StoredTranscriptFold> Read(TemporaryDatabase database) => database.ReadRows("""
      SELECT f.session_id, f.history_revision, f.run_id, f.first_entry_ordinal, f.answer_entry_ordinal, r.working_ms
      FROM transcript_folds f JOIN execution_runs r ON r.session_id = f.session_id AND r.run_id = f.run_id
      ORDER BY f.first_entry_ordinal;
      """, row => new StoredTranscriptFold(Guid.Parse(row.GetString(0)), row.GetInt64(1), Guid.Parse(row.GetString(2)),
          row.GetInt64(3), row.GetInt64(4), row.IsDBNull(5) ? null : row.GetInt64(5)));

  internal static List<StoredFoldEntry> ReadEntries(TemporaryDatabase database, StoredTranscriptFold fold) => database.ReadRows($"""
      SELECT role, tool_name FROM execution_messages WHERE session_id = '{fold.SessionId:D}'
          AND history_revision = {fold.HistoryRevision} AND ordinal BETWEEN {fold.FirstEntryOrdinal} AND {fold.AnswerEntryOrdinal}
      ORDER BY ordinal;
      """, row => new StoredFoldEntry((TranscriptEntryKind)row.GetInt64(0),
          row.IsDBNull(1) ? null : row.GetString(1)));
}

internal sealed record StoredTranscriptFold(Guid SessionId, long HistoryRevision, Guid RunId,
    long FirstEntryOrdinal, long AnswerEntryOrdinal, long? WorkingMilliseconds);

internal sealed record StoredFoldEntry(TranscriptEntryKind Kind, string? ToolName);
