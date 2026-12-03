using System.Text.Json;
using Urd.Core.Sessions;

namespace Urd.Core.Storage;

public sealed partial class UrdStore {
  internal TranscriptSyncSource? ReadTranscriptSyncSource(Guid sessionId) => database.Read(transaction =>
      database.QuerySingleOrDefault(transaction, """
          SELECT history_revision, position_version FROM sessions WHERE session_id = $session;
          """, row => new TranscriptSyncSource(row.Long("history_revision"), row.Long("position_version")),
          ("$session", sessionId)));

  internal Guid[] ReadTranscriptSyncPlacements(Guid sessionId, long revision) => database.Read(transaction =>
      database.Query(transaction, """
          SELECT m.message_id FROM transcript_positions p JOIN execution_messages m ON m.ordinal = p.entry_ordinal
          WHERE p.session_id = $session AND p.history_revision = $revision AND p.kind = 0
          ORDER BY p.rank DESC LIMIT 32;
          """, row => row.Guid("message_id"), ("$session", sessionId), ("$revision", revision)).ToArray());

  internal long ReadTranscriptSyncSourceExtent(Guid session, TranscriptEntryRef entry) {
    const int rowAllowance = 256;
    long weight = database.Read(transaction => database.Scalar<long>(transaction, """
        SELECT p.weight FROM execution_messages m JOIN transcript_positions p ON p.entry_ordinal = m.ordinal
        WHERE m.session_id = $session AND m.history_revision = $revision AND m.run_id = $run
            AND m.message_id = $entry AND m.role = $kind;
        """, ("$session", session), ("$revision", entry.HistoryRevision), ("$run", entry.ExecutionId),
        ("$entry", entry.EntryId), ("$kind", (int)entry.Kind)));
    return Math.Max(0, weight - rowAllowance);
  }

  internal bool HasTranscriptSyncEntries(Guid sessionId, long revision, long[] ordinals) => ordinals.Length == 0
      || database.Read(transaction => database.Scalar<long>(transaction, """
          SELECT count(*) FROM json_each($ordinals) wanted CROSS JOIN execution_messages m ON m.ordinal = wanted.value
          WHERE m.session_id = $session AND m.history_revision = $revision;
          """, ("$ordinals", JsonSerializer.Serialize(ordinals)), ("$session", sessionId), ("$revision", revision)) == ordinals.Length);
}
