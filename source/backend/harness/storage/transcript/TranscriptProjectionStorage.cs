using System.Text.Json;
using Microsoft.Data.Sqlite;
using Urd.Core.Sessions;
using Urd.Core.TranscriptProjection;

namespace Urd.Core.Storage;

// Bounded source windows use the durable position index without opening a live session.
internal sealed class TranscriptProjectionStorage(Database database, TranscriptHistoryReader history,
    TranscriptPositionReader positions, MessageContentReader content) {
  internal TranscriptProjectionPlan Read(Guid sessionId, long revision, TranscriptEntryRef? anchor, int neighbors) =>
      database.Read<TranscriptProjectionPlan>(transaction => {
        TranscriptPositionState state = positions.State(transaction, sessionId, revision);
        string? directory = database.Scalar<string?>(transaction,
            "SELECT working_directory FROM sessions WHERE session_id = $session;", ("$session", sessionId));
        if (state.EntryCount == 0 && anchor is null)
          return new(state, directory, [], 0);

        long target = anchor is null ? state.EntryCount - 1 : FindRank(transaction, sessionId, anchor);
        List<ProjectionPosition> rows = ReadPositions(transaction, state, target, neighbors, anchor is null);
        var page = history.ReadSelected(transaction, sessionId, revision, rows.Select(row => row.Ordinal).ToArray(),
            hasBefore: false, hasAfter: false);
        Dictionary<long, TranscriptChildFacts> children = ReadChildren(transaction, state, rows, page);
        var entries = new TranscriptProjectionEntry[rows.Count];
        for (int index = 0; index < entries.Length; index++) {
          ProjectionPosition row = rows[index];
          entries[index] = new(row.Ordinal, row.Rank, row.Weight, page.Entries[index],
              children.GetValueOrDefault(row.Ordinal), row.Fold);
        }
        return new(state, directory, entries, (int)(target - rows[0].Rank));
      });

  internal TranscriptProjectionPlan ReadProjected(Guid sessionId, long revision, TranscriptProjectionTarget target,
      TranscriptFoldOptions folds, int neighbors) => database.Read<TranscriptProjectionPlan>(transaction => {
    TranscriptPositionState rawState = positions.State(transaction, sessionId, revision);
    TranscriptPosition? exact = target.Anchor is null ? null : database.QuerySingleOrDefault(transaction,
        TranscriptPositionReader.AnchorSql, row => TranscriptPositionReader.Position(row, revision),
        ("$session", sessionId), ("$revision", revision), ("$run", target.Anchor.Entry.ExecutionId),
        ("$kind", (int)target.Anchor.Entry.Kind), ("$entry", target.Anchor.Entry.EntryId))
        ?? throw new KeyNotFoundException("The anchor does not belong to this transcript.");
    if (exact is not null)
      ValidateAnchorExtent(target, exact);

    var folded = new FoldedTranscriptPositionReader(database, history);
    long version = folded.Version(transaction, rawState);
    double fraction = target.Kind == TranscriptProjectionTargetKind.Tail ? 1 : target.Fraction;
    var selected = folded.Read(transaction, rawState, version, folds.OpenExecutions, fraction, exact,
        target.Kind == TranscriptProjectionTargetKind.Neighbor ? target.Direction : 0, neighbors * 2 + 1);
    string? directory = database.Scalar<string?>(transaction,
        "SELECT working_directory FROM sessions WHERE session_id = $session;", ("$session", sessionId));
    if (selected.Target is null)
      return new(rawState, directory, [], 0, new(selected.State, version, null, null));

    var keys = selected.Entries.Select(entry => entry.Descriptor.Entry).ToArray();
    var rows = database.Query(transaction, """
        SELECT p.entry_ordinal, p.rank, p.weight, f.first_entry_ordinal, f.answer_entry_ordinal, r.working_ms
        FROM json_each($keys) key
        CROSS JOIN execution_messages m ON m.run_id = key.value ->> 'ExecutionId'
            AND m.message_id = key.value ->> 'EntryId' AND m.role = key.value ->> 'Kind'
            AND m.session_id = $session AND m.history_revision = $revision
        CROSS JOIN transcript_positions p ON p.entry_ordinal = m.ordinal
        LEFT JOIN transcript_folds f ON f.run_id = m.run_id AND p.entry_ordinal BETWEEN f.first_entry_ordinal AND f.answer_entry_ordinal
        LEFT JOIN execution_runs r ON r.run_id = f.run_id
        ORDER BY CAST(key.key AS INTEGER);
        """, row => new ProjectionPosition(row.Long("entry_ordinal"), row.Long("rank"), row.Long("weight"),
            row.NullableLong("first_entry_ordinal") is long first
                ? new(first, row.Long("answer_entry_ordinal"), row.NullableLong("working_ms")) : null),
        ("$keys", JsonSerializer.Serialize(keys)), ("$session", sessionId), ("$revision", revision));
    if (rows.Count != selected.Entries.Count)
      throw new InvalidOperationException("Folded transcript positions do not match history.");
    var page = new TranscriptHistoryPage(sessionId, revision, selected.Entries.Select(entry => entry.Descriptor).ToArray(),
        selected.HasBefore, selected.HasAfter, selected.Settlements);
    Dictionary<long, TranscriptChildFacts> children = ReadChildren(transaction, rawState, rows, page);
    var entries = new TranscriptProjectionEntry[rows.Count];
    for (int index = 0; index < entries.Length; index++) {
      var row = rows[index];
      var entry = selected.Entries[index];
      bool collapsed = entry.Work is { First: true } && !folds.OpenExecutions.Contains(entry.Work.ExecutionId);
      entries[index] = new(row.Ordinal, entry.Position.Rank, row.Weight, entry.Descriptor,
          children.GetValueOrDefault(row.Ordinal), row.Fold, collapsed);
    }
    int targetIndex = (int)(selected.Target.Rank - selected.Entries[0].Position.Rank);
    var canonical = target.Anchor;
    var targetEntry = entries[targetIndex];
    long extent = targetEntry.Entry.Text is null || targetEntry.Collapsed ? 0 : targetEntry.Weight - 256;
    if (target.Kind == TranscriptProjectionTargetKind.Tail
        || target.Kind == TranscriptProjectionTargetKind.Neighbor && target.Direction < 0) {
      canonical = new(selected.Target.Entry, checked((int)extent), Before: extent > 0);
    } else if (target.Kind == TranscriptProjectionTargetKind.Fraction) {
      long weight = target.Fraction >= 1 ? selected.State.TotalWeight - 1 : (long)(target.Fraction * selected.State.TotalWeight);
      long header = selected.Entries[targetIndex].Work is { First: true } && !targetEntry.Collapsed ? 512 : 256;
      int offset = checked((int)Math.Clamp(weight - selected.Target.PrefixWeight - header, 0, extent));
      canonical = new(selected.Target.Entry, offset);
    } else if (canonical is null || canonical.Entry != selected.Target.Entry || targetEntry.Collapsed) {
      canonical = new(selected.Target.Entry, 0);
    }
    return new(rawState, directory, entries, targetIndex, new(selected.State, version, selected.Target, canonical));
  });

  private static void ValidateAnchorExtent(TranscriptProjectionTarget target, TranscriptPosition exact) {
    long extent = exact.Entry.Kind is TranscriptEntryKind.User or TranscriptEntryKind.Text ? exact.Weight - 256 : 0;
    if (target.Anchor!.Utf8Offset > extent)
      throw new ArgumentOutOfRangeException(nameof(target), "The anchor lies outside the committed source extent.");
  }

  internal long? ReadVersion(Guid sessionId, long revision) => database.Read(transaction =>
      database.Scalar<long?>(transaction, "SELECT position_version FROM sessions WHERE session_id = $s AND history_revision = $r;",
          ("$s", sessionId), ("$r", revision)));

  // An append may advance the version while an older coherent window is built. The exact identities
  // still authorize it, but an edit, close or same-revision retraction must not expose removed entries.
  internal (bool Current, TranscriptExactKey? StaleExact) ReadWindowFence(TranscriptPositionState state, long[] ordinals,
      long? workVersion, List<TranscriptExactKey>? exactKeys) => database.Read<(bool, TranscriptExactKey?)>(transaction => {
    if (exactKeys?.Find(key => !content.IsExactSourceCurrent(transaction, key)) is { } stale)
      return (false, stale);
    TranscriptPositionState current = positions.State(transaction, state.SessionId, state.HistoryRevision);
    if (workVersion is not null && (current.PositionVersion != state.PositionVersion
        || new FoldedTranscriptPositionReader(database, history).Version(transaction, current) != workVersion))
      return (false, null);
    if (current.PositionVersion == state.PositionVersion || ordinals.Length == 0)
      return (true, null);
    bool valid = database.Scalar<long>(transaction, """
        SELECT count(*) FROM json_each($ordinals) keys CROSS JOIN execution_messages m ON m.ordinal = keys.value
        WHERE m.session_id = $session AND m.history_revision = $revision;
        """, ("$ordinals", JsonSerializer.Serialize(ordinals)), ("$session", state.SessionId),
        ("$revision", state.HistoryRevision)) == ordinals.Length;
    return (valid, null);
  });

  internal Dictionary<long, TranscriptManagedImage[]> ReadManagedImages(TranscriptImageKey[] keys) {
    if (keys.Length == 0)
      return [];
    return database.Read(transaction => database.Query(transaction, """
        SELECT i.message_ordinal, i.image_key, i.byte_length, i.width, i.height FROM json_each($keys) sought
        CROSS JOIN markdown_images i ON i.message_ordinal = sought.value ->> 'EntryOrder'
            AND i.image_key = sought.value ->> 'Key';
        """, row => (Ordinal: row.Long("message_ordinal"), Image: new TranscriptManagedImage(
            row.String("image_key"), row.Int("byte_length"), row.NullableInt("width"), row.NullableInt("height"))),
        ("$keys", JsonSerializer.Serialize(keys)))
        .GroupBy(row => row.Ordinal).ToDictionary(group => group.Key, group => group.Select(row => row.Image).ToArray()));
  }

  private long FindRank(SqliteTransaction transaction, Guid sessionId, TranscriptEntryRef anchor) =>
      database.QuerySingleOrDefault(transaction, TranscriptPositionReader.AnchorSql,
          row => (long?)row.Long("rank"), ("$session", sessionId), ("$revision", anchor.HistoryRevision),
          ("$run", anchor.ExecutionId), ("$kind", (int)anchor.Kind), ("$entry", anchor.EntryId))
          ?? throw new KeyNotFoundException("The anchor does not belong to this transcript.");

  private List<ProjectionPosition> ReadPositions(SqliteTransaction transaction, TranscriptPositionState state,
      long target, int neighbors, bool tail) => database.Query(transaction, """
      SELECT p.rank, p.weight, p.entry_ordinal, f.first_entry_ordinal, f.answer_entry_ordinal, r.working_ms
      FROM transcript_positions p CROSS JOIN execution_messages m ON m.ordinal = p.entry_ordinal
      LEFT JOIN transcript_folds f ON f.run_id = m.run_id AND p.entry_ordinal BETWEEN f.first_entry_ordinal AND f.answer_entry_ordinal
      LEFT JOIN execution_runs r ON r.run_id = f.run_id
      WHERE p.session_id = $session AND p.history_revision = $revision AND p.rank BETWEEN $start AND $end
      ORDER BY p.rank;
      """, row => new ProjectionPosition(row.Long("entry_ordinal"), row.Long("rank"), row.Long("weight"),
          row.NullableLong("first_entry_ordinal") is long first
              ? new(first, row.Long("answer_entry_ordinal"), row.NullableLong("working_ms")) : null),
      ("$session", state.SessionId), ("$revision", state.HistoryRevision),
      ("$start", Math.Max(0, target - neighbors)), ("$end", tail ? target : target + neighbors));

  private Dictionary<long, TranscriptChildFacts> ReadChildren(SqliteTransaction transaction,
      TranscriptPositionState state, List<ProjectionPosition> positions, TranscriptHistoryPage page) {
    long[] ordinals = positions.Where((_, index) => page.Entries[index].Tool?.Name == "subagent")
        .Select(row => row.Ordinal).ToArray();
    if (ordinals.Length == 0)
      return [];
    return database.Query(transaction, ChildSql, ReadChildFacts,
        ("$session", state.SessionId), ("$revision", state.HistoryRevision),
        ("$ordinals", JsonSerializer.Serialize(ordinals))).ToDictionary(row => row.Ordinal, row => row.Child);
  }

  private static (long Ordinal, TranscriptChildFacts Child) ReadChildFacts(SqliteDataReader row) {
    var selection = LlmSelectionJson.Read(row.NullableString("selection"));
    long priced = row.Long("priced");
    return (row.Long("ordinal"), new(row.Guid("session_id"), row.NullableString("title"), selection?.ModelId,
        priced == 0 ? null : row.Long("cost") / 1_000_000_000m, row.Bool("partial")));
  }

  private const string ChildSql = """
      SELECT m.ordinal, child.session_id, title.title, COALESCE(r.llm_selection_json, d.llm_selection_json) AS selection,
          COALESCE(own.cost_nano_usd, 0) + COALESCE(nested.cost_nano_usd, 0) AS cost,
          COALESCE(own.priced_requests, 0) + COALESCE(nested.priced_requests, 0) AS priced,
          COALESCE(own.unknown_requests, 0) + COALESCE(nested.unknown_requests, 0) > 0 AS partial
      FROM json_each($ordinals) keys CROSS JOIN execution_messages m ON m.ordinal = keys.value
      JOIN sessions child ON child.parent_session_id = m.session_id AND child.owning_call_id = m.call_id
          AND (child.owning_request_id = m.request_id OR ($revision = 0 AND child.owning_request_id IS NULL
              AND (SELECT count(*) FROM sessions other WHERE other.parent_session_id = m.session_id
                  AND other.owning_call_id = m.call_id) = 1
              AND m.request_id = (SELECT CASE WHEN count(*) = 1 THEN min(t.request_id) END
                  FROM execution_tools t JOIN execution_runs owner ON owner.run_id = t.run_id
                  WHERE owner.session_id = m.session_id AND owner.history_revision = 0
                      AND t.call_id = m.call_id AND t.name = 'subagent' AND t.started = 1)))
      LEFT JOIN session_prepass_title title ON title.session_id = child.session_id
      LEFT JOIN execution_runs r ON r.run_id = (SELECT latest.run_id FROM execution_runs latest
          WHERE latest.session_id = child.session_id AND latest.history_revision = child.history_revision
          ORDER BY latest.ordinal DESC LIMIT 1)
      LEFT JOIN input_decisions d ON d.session_id = r.session_id AND d.input_id = r.input_id
      LEFT JOIN session_usage_rollups own ON own.session_id = child.session_id AND own.descendants = 0
      LEFT JOIN session_usage_rollups nested ON nested.session_id = child.session_id AND nested.descendants = 1
      WHERE m.session_id = $session;
      """;

  private readonly record struct ProjectionPosition(long Ordinal, long Rank, long Weight, TranscriptFoldFacts? Fold);
}
