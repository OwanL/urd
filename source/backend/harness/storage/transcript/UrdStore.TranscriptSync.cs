using System.Text.Json;
using Urd.Core.Sessions;
using Urd.Core.TranscriptProjection;

namespace Urd.Core.Storage;

public sealed partial class UrdStore {
  internal TranscriptSyncSource? ReadTranscriptSyncSource(Guid sessionId) => database.Read(transaction =>
      database.QuerySingleOrDefault(transaction, """
          SELECT history_revision, position_version FROM sessions WHERE session_id = $session;
          """, row => new TranscriptSyncSource(row.Long("history_revision"), row.Long("position_version")),
          ("$session", sessionId)));

  internal TranscriptSourceAnchor? ReadTranscriptSyncFraction(Guid sessionId, long revision, double fraction) =>
      database.Read(transaction => {
        var state = Positions.State(transaction, sessionId, revision);
        if (state.EntryCount == 0)
          return null;
        long offset = fraction >= 1 ? state.TotalWeight - 1 : (long)(fraction * state.TotalWeight);
        TranscriptPosition position = database.QuerySingleOrDefault(transaction, TranscriptPositionReader.LocateSql,
            row => TranscriptPositionReader.Position(row, revision), ("$session", sessionId), ("$revision", revision),
            ("$offset", offset)) ?? throw new InvalidOperationException("The transcript position is missing.");
        const int rowAllowance = 256;
        int withinEntry = position.Entry.Kind is TranscriptEntryKind.User or TranscriptEntryKind.Text
            ? (int)Math.Clamp(offset - position.PrefixWeight, 0, Math.Clamp(position.Weight - rowAllowance, 0, int.MaxValue)) : 0;
        return new TranscriptSourceAnchor(position.Entry, withinEntry, Before: fraction >= 1);
      });

  internal Guid[] ReadTranscriptSyncPlacements(Guid sessionId, long revision) => database.Read(transaction =>
      database.Query(transaction, """
          SELECT m.message_id FROM transcript_positions p JOIN execution_messages m ON m.ordinal = p.entry_ordinal
          WHERE p.session_id = $session AND p.history_revision = $revision AND p.kind = 0
          ORDER BY p.rank DESC LIMIT 32;
          """, row => row.Guid("message_id"), ("$session", sessionId), ("$revision", revision)).ToArray());

  internal TranscriptSyncNeighbor? ReadTranscriptSyncNeighbor(Guid session, TranscriptEntryRef entry, bool before) =>
      database.Read(transaction => database.QuerySingleOrDefault(transaction, """
          SELECT here.weight, neighbor.weight AS neighbor_weight, neighbor.kind, target.run_id, target.message_id
          FROM execution_messages m JOIN transcript_positions here ON here.entry_ordinal = m.ordinal
          LEFT JOIN transcript_positions neighbor ON neighbor.session_id = here.session_id
              AND neighbor.history_revision = here.history_revision AND neighbor.rank = here.rank + $step
          LEFT JOIN execution_messages target ON target.ordinal = neighbor.entry_ordinal
          WHERE m.session_id = $session AND m.history_revision = $revision AND m.run_id = $run
              AND m.message_id = $entry AND m.role = $kind;
          """, row => new TranscriptSyncNeighbor(row.Long("weight"),
              row.NullableLong("neighbor_weight") ?? 0,
              row.NullableString("message_id") is null ? null
                  : new(row.Guid("run_id"), row.Guid("message_id"), (TranscriptEntryKind)row.Int("kind"), entry.HistoryRevision)),
          ("$session", session), ("$revision", entry.HistoryRevision), ("$run", entry.ExecutionId),
          ("$entry", entry.EntryId), ("$kind", (int)entry.Kind), ("$step", before ? -1 : 1)));

  internal bool HasTranscriptSyncEntries(Guid sessionId, long revision, long[] ordinals) => ordinals.Length == 0
      || database.Read(transaction => database.Scalar<long>(transaction, """
          SELECT count(*) FROM json_each($ordinals) wanted CROSS JOIN execution_messages m ON m.ordinal = wanted.value
          WHERE m.session_id = $session AND m.history_revision = $revision;
          """, ("$ordinals", JsonSerializer.Serialize(ordinals)), ("$session", sessionId), ("$revision", revision)) == ordinals.Length);
}
