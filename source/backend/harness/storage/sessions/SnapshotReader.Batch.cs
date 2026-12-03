using Urd.Core.Execution;
using Urd.Core.Providers;
using Urd.Core.Sessions;

namespace Urd.Core.Storage;

internal sealed partial class SnapshotReader {
  internal IReadOnlyDictionary<Guid, StoredSessionMetrics> ReadMetricsBatch(IReadOnlyList<Guid> sessionIds) {
    ArgumentNullException.ThrowIfNull(sessionIds);
    if (sessionIds.Count > 128)
      throw new ArgumentOutOfRangeException(nameof(sessionIds));
    if (sessionIds.Count == 0)
      return new Dictionary<Guid, StoredSessionMetrics>();

    Guid[] ids = sessionIds.Distinct().ToArray();
    var parameters = ids.Select((id, index) => ($"$id{index}", (object?)id)).ToArray();
    string values = string.Join(", ", parameters.Select(parameter => $"({parameter.Item1})"));
    string floor = StoredContextUsage.RevisionFloorSql.Replace("$revision", "s.history_revision", StringComparison.Ordinal)
        .Replace("$session", "s.session_id", StringComparison.Ordinal);
    return database.Read(transaction => {
      string sql = $"""
        WITH requested(session_id) AS (VALUES {values}), facts AS (
          SELECT s.session_id, s.history_revision, s.completed_working_ms, s.working_time_incomplete,
              (SELECT run_id FROM execution_runs WHERE session_id = s.session_id
                  AND outcome IS NULL AND queued_after_compaction IS NULL LIMIT 1) AS unsettled,
              (SELECT run_id FROM execution_runs WHERE session_id = s.session_id AND outcome IS NOT NULL
                  ORDER BY ordinal DESC LIMIT 1) AS settled,
              (SELECT compaction_id FROM session_compactions WHERE session_id = s.session_id
                  AND history_revision = s.history_revision ORDER BY ordinal DESC LIMIT 1) AS boundary,
              (SELECT run_id FROM execution_runs r WHERE r.session_id = s.session_id
                  AND r.history_revision = s.history_revision AND r.ordinal >= ({floor})
                  AND EXISTS (SELECT 1 FROM execution_requests a WHERE a.run_id = r.run_id AND a.attempt = 2)
                  ORDER BY r.ordinal DESC LIMIT 1) AS attempted
          FROM requested i JOIN sessions s ON s.session_id = i.session_id
        )
        SELECT s.session_id, s.history_revision, s.completed_working_ms, s.working_time_incomplete,
            s.unsettled, active.stopping, COALESCE(s.unsettled, s.settled) AS latest,
            COALESCE(l.llm_selection_json, d.llm_selection_json) AS selection,
            c.tokens_after, s.boundary, q.compaction_id AS request_boundary, q.run_id AS attempted,
            q.usage_json, COALESCE(a.llm_selection_json, ad.llm_selection_json) AS attempted_selection
        FROM facts s
        LEFT JOIN execution_runs active ON active.run_id = s.unsettled
        LEFT JOIN execution_runs l ON l.run_id = COALESCE(s.unsettled, s.settled)
        LEFT JOIN input_decisions d ON d.session_id = l.session_id AND d.input_id = l.input_id
        LEFT JOIN session_compactions c ON c.compaction_id = s.boundary
        LEFT JOIN execution_requests q ON q.request_id = (SELECT request_id FROM execution_requests
            WHERE run_id = s.attempted AND attempt = 2 ORDER BY request_index DESC LIMIT 1)
        LEFT JOIN execution_runs a ON a.run_id = q.run_id
        LEFT JOIN input_decisions ad ON ad.session_id = a.session_id AND ad.input_id = a.input_id;
        """;
      var rows = database.Query(transaction, sql, row => (
          Id: row.Guid("session_id"), Revision: row.Long("history_revision"),
          Time: new SessionMetricsTime(row.Long("completed_working_ms"), null, row.Bool("working_time_incomplete")),
          Unsettled: row.NullableGuid("unsettled"), Stopping: row.NullableGuid("unsettled") is not null && row.Bool("stopping"),
          Latest: row.NullableGuid("latest"), Selection: LlmSelectionJson.Read(row.NullableString("selection")),
          Estimate: row.NullableLong("tokens_after"), Boundary: row.NullableGuid("boundary"),
          RequestBoundary: row.NullableGuid("request_boundary"), Attempted: row.NullableGuid("attempted"),
          Tokens: StoredContextUsage.ReadTokens(row.NullableString("usage_json")),
          AttemptedSelection: row.NullableString("attempted_selection")), parameters);
      var result = new Dictionary<Guid, StoredSessionMetrics>();
      var fallback = new HashSet<Guid>();
      foreach (var row in rows) {
        SessionContextUsage? usage = row.Estimate is long estimate ? new(estimate, SessionContextUsageSource.Estimated) : null;
        if (row.Attempted is Guid attempted && row.Boundary == row.RequestBoundary && row.Selection is not null) {
          if (row.Tokens is long measured) {
            if (attempted == row.Latest)
              usage = new(measured, SessionContextUsageSource.Measured);
            else if (Compatible(row.Selection, LlmSelectionJson.Read(row.AttemptedSelection)))
              usage = new(measured, SessionContextUsageSource.LastMeasured);
          } else {
            fallback.Add(row.Id);
          }
        }
        result.Add(row.Id, new(row.Revision, row.Unsettled, row.Stopping, row.Time, usage, row.Selection?.ContextWindow));
      }
      if (fallback.Count == 0)
        return result;

      // Match the scalar's 16 most recent runs and 16 requests per run, including invalid usage.
      var fallbackParameters = fallback.Select((id, index) => ($"$fallback{index}", (object?)id)).ToArray();
      string fallbackValues = string.Join(", ", fallbackParameters.Select(parameter => $"({parameter.Item1})"));
      string fallbackSql = $"""
        WITH requested(session_id) AS (VALUES {fallbackValues})
        SELECT s.session_id, r.run_id, q.usage_json,
            COALESCE(r.llm_selection_json, d.llm_selection_json) AS selection
        FROM requested i JOIN sessions s ON s.session_id = i.session_id
        JOIN execution_runs r ON r.run_id IN (SELECT run_id FROM execution_runs
            WHERE session_id = s.session_id AND history_revision = s.history_revision
            AND ordinal >= ({floor}) ORDER BY ordinal DESC LIMIT 16)
        JOIN execution_requests q ON q.request_id IN (SELECT request_id FROM execution_requests
            WHERE run_id = r.run_id AND attempt = 2 ORDER BY request_index DESC LIMIT 16)
        LEFT JOIN input_decisions d ON d.session_id = r.session_id AND d.input_id = r.input_id
        WHERE q.compaction_id IS (SELECT compaction_id FROM session_compactions
            WHERE session_id = s.session_id AND history_revision = s.history_revision ORDER BY ordinal DESC LIMIT 1)
            AND q.usage_json IS NOT NULL
        ORDER BY s.session_id, r.ordinal DESC, q.request_index DESC;
        """;
      var byId = rows.ToDictionary(row => row.Id);
      using var command = database.Command(transaction, fallbackSql, fallbackParameters);
      using var reader = command.ExecuteReader();
      while (fallback.Count > 0 && reader.Read()) {
        Guid id = reader.Guid("session_id");
        if (!fallback.Contains(id) || StoredContextUsage.ReadTokens(reader.NullableString("usage_json")) is not long tokens)
          continue;
        fallback.Remove(id); // The first valid measurement wins, even if incompatible.
        var row = byId[id];
        if (reader.Guid("run_id") == row.Latest || Compatible(row.Selection!, LlmSelectionJson.Read(reader.NullableString("selection"))))
          result[id] = result[id] with { ContextUsage = new(tokens, SessionContextUsageSource.LastMeasured) };
      }
      return result;
    });
  }

  private static bool Compatible(LlmSelection current, LlmSelection? earlier) => earlier is not null
      && earlier.ModelId == current.ModelId && earlier.EffectiveApi == current.EffectiveApi
      && ProviderManager.SameBinding(earlier.Connection, current.Connection);

  internal (long HistoryRevision, Guid? UnsettledExecutionId, ExecutionOutcome? LastOutcome, string? Title)
      ReadTabState(Guid sessionId) => database.Read(transaction => {
        var state = database.QuerySingleOrDefault(transaction, """
            SELECT s.history_revision, t.title,
                (SELECT run_id FROM execution_runs WHERE session_id = s.session_id AND outcome IS NULL
                    AND queued_after_compaction IS NULL LIMIT 1) AS unsettled,
                (SELECT outcome FROM execution_runs WHERE session_id = s.session_id AND outcome IS NOT NULL
                    ORDER BY ordinal DESC LIMIT 1) AS last_outcome
            FROM sessions s LEFT JOIN session_prepass_title t ON t.session_id = s.session_id
            WHERE s.session_id = $session;
            """, row => (Found: true, Revision: row.Long("history_revision"),
                Unsettled: row.NullableGuid("unsettled"), Outcome: row.NullableLong("last_outcome"),
                Title: row.NullableString("title")), ("$session", sessionId));
        if (!state.Found)
          throw new KeyNotFoundException($"Session {sessionId} does not exist.");
        return (state.Revision, state.Unsettled,
            state.Outcome is long outcome ? (ExecutionOutcome?)outcome : null, state.Title);
      });
}
