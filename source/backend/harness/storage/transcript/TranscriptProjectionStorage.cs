using System.Text.Json;
using Microsoft.Data.Sqlite;
using Urd.Core.Execution;
using Urd.Core.Sessions;
using Urd.Core.TranscriptProjection;

namespace Urd.Core.Storage;

// Bounded source windows use the durable position index without opening a live session.
internal sealed class TranscriptProjectionStorage(Database database, TranscriptHistoryReader history,
    TranscriptPositionReader positions, MessageContentReader content) {
  private int readerOpen;

  internal void AcquireReader() {
    if (Interlocked.Exchange(ref readerOpen, 1) != 0)
      throw new InvalidOperationException("A transcript projection reader is already open for this store.");
  }

  internal void ReleaseReader() => Volatile.Write(ref readerOpen, 0);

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
    var selected = folded.ReadRows(transaction, rawState, version, folds.OpenExecutions, fraction, exact,
        target.Kind == TranscriptProjectionTargetKind.Neighbor ? target.Direction : 0, neighbors * 2 + 1);
    string? directory = database.Scalar<string?>(transaction,
        "SELECT working_directory FROM sessions WHERE session_id = $session;", ("$session", sessionId));
    if (selected.Target is null)
      return new(rawState, directory, [], 0, new(selected.State, version, null), null);

    Dictionary<long, TranscriptChildFacts> children = ReadChildren(transaction, rawState, selected.Rows);
    var choices = ReadQuestionChoices(transaction, rawState, selected.Rows);
    Guid[] runs = selected.Rows.Where(row => row.Fold?.FirstOrder == row.Ordinal)
        .Select(row => row.Descriptor.Entry.ExecutionId).Distinct().ToArray();
    Guid[] boundaries = selected.Rows.SelectMany(row => row.Descriptor.Preparation ?? [])
        .Select(summary => summary.BoundaryId).Distinct().ToArray();
    var preparation = history.ReadFoldPreparation(transaction, sessionId, revision, runs, boundaries);
    var byRun = preparation.ToLookup(item => item.Run, item => item.Summary);
    var byBoundary = preparation.ToLookup(item => item.Summary.BoundaryId, item => item.Summary.Category);
    var entries = new TranscriptProjectionEntry[selected.Rows.Count];
    for (int index = 0; index < entries.Length; index++) {
      var row = selected.Rows[index];
      bool collapsed = row.Work is { First: true } && !folds.OpenExecutions.Contains(row.Work.ExecutionId);
      long sourceBytes = row.Descriptor.Text is null || collapsed ? 0 : row.RawWeight - 256;
      TranscriptFoldFacts? fold = row.Fold;
      if (fold?.FirstOrder == row.Ordinal && byRun[row.Descriptor.Entry.ExecutionId].ToArray() is { Length: > 0 } summaries)
        fold = fold with { Preparation = summaries };
      string[] inWork = row.Descriptor.Preparation?.SelectMany(summary => byBoundary[summary.BoundaryId]
          .Where(category => category == summary.Category)).ToArray() ?? [];
      entries[index] = new(row.Ordinal, row.Position.Rank, sourceBytes, row.Position.PrefixWeight,
          row.Position.Weight, row.Descriptor, children.GetValueOrDefault(row.Ordinal), fold, collapsed,
          inWork.Length == 0 ? null : inWork, choices.GetValueOrDefault(row.Ordinal));
    }
    int targetIndex = (int)(selected.Target.Rank - selected.Rows[0].Position.Rank);
    var canonical = target.Anchor;
    var targetEntry = entries[targetIndex];
    long extent = targetEntry.SourceBytes;
    if (target.Kind == TranscriptProjectionTargetKind.Tail
        || target.Kind == TranscriptProjectionTargetKind.Neighbor && target.Direction < 0) {
      canonical = new(selected.Target.Entry, checked((int)extent), Before: extent > 0);
    } else if (target.Kind == TranscriptProjectionTargetKind.Fraction) {
      long weight = target.Fraction >= 1 ? selected.State.TotalWeight - 1 : (long)(target.Fraction * selected.State.TotalWeight);
      long header = selected.Rows[targetIndex].Work is { First: true } && !targetEntry.Collapsed ? 512 : 256;
      int offset = checked((int)Math.Clamp(weight - selected.Target.PrefixWeight - header, 0, extent));
      canonical = new(selected.Target.Entry, offset);
    } else if (canonical is null || canonical.Entry != selected.Target.Entry || targetEntry.Collapsed) {
      canonical = new(selected.Target.Entry, 0);
    }
    return new(rawState, directory, entries, targetIndex, new(selected.State, version, selected.Target), canonical);
  });

  private static void ValidateAnchorExtent(TranscriptProjectionTarget target, TranscriptPosition exact) {
    long extent = exact.Entry.Kind is TranscriptEntryKind.User or TranscriptEntryKind.Text ? exact.Weight - 256 : 0;
    if (target.Anchor!.Utf8Offset > extent)
      throw new ArgumentOutOfRangeException(nameof(target), "The anchor lies outside the committed source extent.");
  }

  // A whole-message parse can revise an earlier slice when a late definition arrives.
  // Recheck both the formatted source extents and the exact folded viewport facts.
  internal (bool Current, bool SourceChanged) ReadWindowFence(TranscriptPositionState state,
      long workVersion, List<TranscriptProjectionKey> sources) => database.Read<(bool, bool)>(transaction => {
    if (sources.Any(key => !content.IsProjectionSourceCurrent(transaction, key)))
      return (false, true);
    var current = positions.State(transaction, state.SessionId, state.HistoryRevision);
    return (current.PositionVersion == state.PositionVersion
        && new FoldedTranscriptPositionReader(database, history).Version(transaction, current) == workVersion, false);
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

  // Only the row that carries the answer gets a choice. Background starts carry a receipt instead.
  private Dictionary<long, string> ReadQuestionChoices(SqliteTransaction transaction,
      TranscriptPositionState state, IReadOnlyList<FoldedTranscriptPositionReader.Row> rows) {
    long[] ordinals = rows.Where(row => row.Descriptor.Tool is {
          Name: "ask_user", Started: true, Interrupted: false, Outcome: ExecutionOutcome.Completed
        } tool && tool.Background == (row.Descriptor.Entry.Kind == TranscriptEntryKind.ToolCompletion))
        .Select(row => row.Ordinal).ToArray();
    if (ordinals.Length == 0)
      return [];

    // An argument excerpt may omit or truncate the choices. Bound even fully JSON-escaped questions
    // and answers, and never project arbitrary reply text or load results for unrelated tools.
    return database.Query(transaction, """
        SELECT m.ordinal, t.arguments_json, t.result_json
        FROM json_each($ordinals) keys CROSS JOIN execution_messages m ON m.ordinal = keys.value
        JOIN execution_tools t ON t.request_id = m.request_id AND t.call_id = m.call_id
        WHERE m.session_id = $session AND m.history_revision = $revision AND t.name = 'ask_user'
            AND t.error IS NULL AND octet_length(t.arguments_json) <= 524288 AND octet_length(t.result_json) <= 65536;
        """, row => (Ordinal: row.Long("ordinal"), Choice: MatchedChoice(row)),
        ("$session", state.SessionId), ("$revision", state.HistoryRevision), ("$ordinals", JsonSerializer.Serialize(ordinals)))
        .Where(row => row.Choice is not null).ToDictionary(row => row.Ordinal, row => row.Choice!);
  }

  private static string? MatchedChoice(SqliteDataReader row) {
    using JsonDocument input = JsonDocument.Parse(row.String("arguments_json"));
    using JsonDocument result = JsonDocument.Parse(row.String("result_json"));
    if (!input.RootElement.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array
        || !result.RootElement.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String
        || result.RootElement.TryGetProperty("isError", out var error) && error.ValueKind != JsonValueKind.False)
      return null;
    string? answer = text.GetString();
    foreach (var choice in choices.EnumerateArray()) {
      if (choice.ValueKind == JsonValueKind.String && choice.ValueEquals(answer))
        return choice.GetString();
    }
    return null;
  }

  private Dictionary<long, TranscriptChildFacts> ReadChildren(SqliteTransaction transaction,
      TranscriptPositionState state, IReadOnlyList<FoldedTranscriptPositionReader.Row> rows) {
    long[] ordinals = rows.Where(row => row.Descriptor.Tool?.Name == "subagent")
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
}
