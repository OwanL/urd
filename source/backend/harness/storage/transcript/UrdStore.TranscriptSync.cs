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

  internal bool HasTranscriptBoardSource(Guid sessionId, long revision, long[] ordinals) => database.Read(transaction =>
      database.Scalar<long>(transaction, """
          SELECT EXISTS(SELECT 1 FROM sessions s WHERE s.session_id = $session AND s.history_revision = $revision
            AND $count = (SELECT count(*) FROM json_each($ordinals) wanted
              CROSS JOIN execution_messages m ON m.ordinal = wanted.value
              WHERE m.session_id = s.session_id AND m.history_revision = s.history_revision));
          """, ("$session", sessionId), ("$revision", revision), ("$count", ordinals.Length),
          ("$ordinals", JsonSerializer.Serialize(ordinals))) != 0);
}
