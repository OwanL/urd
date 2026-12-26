using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Urd.Core.Context;
using Urd.Core.Execution;
using Urd.Core.Preferences;
using Urd.Core.Providers;
using Urd.Core.Sessions;

namespace Urd.Core.Storage;

// Creates and reads durable session identities, creation order and history revisions.
internal sealed partial class SessionStorage(Database database, Action<Guid> childSummaryChanged) {
  internal SessionRecord CreatePrimary(Guid sessionId, string? workingDirectory = null,
      IReadOnlyList<Guid>? subagentProviders = null) =>
      Create(sessionId, workingDirectory, SessionKind.Primary, null, null, null, subagentProviders);

  internal SessionRecord CreateSubagent(Guid sessionId, Guid parentSessionId, string owningCallId,
      string? workingDirectory = null, Guid? owningRequestId = null) {
    if (parentSessionId == Guid.Empty || parentSessionId == sessionId)
      throw new ArgumentException("Parent session ID must identify a different session.", nameof(parentSessionId));
    if (owningRequestId == Guid.Empty)
      throw new ArgumentException("Owning request ID cannot be empty.", nameof(owningRequestId));
    ArgumentException.ThrowIfNullOrWhiteSpace(owningCallId);
    var child = Create(sessionId, workingDirectory, SessionKind.Subagent, parentSessionId, owningCallId, owningRequestId, null);
    childSummaryChanged(parentSessionId);
    return child;
  }

  private SessionRecord Create(Guid sessionId, string? workingDirectory, SessionKind kind, Guid? parentSessionId,
      string? owningCallId, Guid? owningRequestId, IReadOnlyList<Guid>? subagentProviders) {
    if (sessionId == Guid.Empty)
      throw new ArgumentException("Session ID cannot be empty.", nameof(sessionId));

    return database.Write(transaction => {
      InsertSession(transaction, sessionId, workingDirectory, kind, parentSessionId, owningCallId, owningRequestId,
          subagentProviders);
      database.Execute(transaction, "INSERT INTO session_creation (session_id) VALUES ($id);", ("$id", sessionId));
      return new SessionRecord(sessionId, 0, workingDirectory, kind, parentSessionId, owningCallId, owningRequestId, null);
    });
  }

  private void InsertSession(SqliteTransaction transaction, Guid sessionId, string? workingDirectory, SessionKind kind,
      Guid? parentSessionId, string? owningCallId, Guid? owningRequestId, IReadOnlyList<Guid>? subagentProviders) =>
      database.Execute(transaction, """
        INSERT INTO sessions (session_id, history_revision, working_directory, kind, parent_session_id,
            owning_call_id, owning_request_id, subagent_providers_json)
        VALUES ($id, 0, $directory, $kind, $parent, $call, $request, $providers);
        """, ("$id", sessionId), ("$directory", workingDirectory), ("$kind", (int)kind), ("$parent", parentSessionId),
        ("$call", owningCallId), ("$request", owningRequestId), ("$providers", SerializeProviders(subagentProviders)));

  internal SessionIdPage ListPrimaryIds(string? cursor) {
    long boundary = 0;
    if (cursor is not null && (!long.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out boundary)
        || boundary <= 0))
      throw new ArgumentException("Session cursor must be a positive Int64 decimal string.", nameof(cursor));

    return database.Read(transaction => {
      LlmSelection? latestSelection = cursor is null ? ReadLatestHumanSelection(transaction) : null;
      using SqliteCommand command = cursor is null
          ? database.Command(transaction, """
              SELECT c.session_id, c.ordinal FROM session_creation c JOIN sessions s ON s.session_id = c.session_id
              WHERE s.kind = $kind ORDER BY c.ordinal DESC LIMIT 61;
              """, ("$kind", (int)SessionKind.Primary))
          : database.Command(transaction, """
              SELECT c.session_id, c.ordinal FROM session_creation c JOIN sessions s ON s.session_id = c.session_id
              WHERE s.kind = $kind AND c.ordinal < $cursor ORDER BY c.ordinal DESC LIMIT 61;
              """, ("$kind", (int)SessionKind.Primary), ("$cursor", boundary));
      using SqliteDataReader reader = command.ExecuteReader();
      var ids = new List<Guid>(60);
      long lastOrdinal = 0;
      while (ids.Count < 60 && reader.Read()) {
        ids.Add(reader.Guid("session_id"));
        lastOrdinal = reader.Long("ordinal");
      }

      string? nextCursor = reader.Read() ? lastOrdinal.ToString(CultureInfo.InvariantCulture) : null;
      return new SessionIdPage(ids, nextCursor, latestSelection);
    });
  }

  // Count the same prompts as the queue view: waiting plus admitted but unclaimed. Probe the
  // waiting and pending indexes separately so retained receipts don't make listing grow with history.
  internal IReadOnlyList<SessionSummary> ReadSummaries(SessionIdPage page) => database.Read(transaction =>
      database.Query(transaction, """
          SELECT s.session_id, t.title, s.snoozed_until_ms, r.run_id,
              (SELECT COUNT(*) FROM prompt_queue WHERE session_id = s.session_id AND admission = 0) +
              (SELECT COUNT(*) FROM execution_inputs i JOIN prompt_queue p USING (session_id, input_id)
                  WHERE i.run_id = r.run_id AND i.request_id IS NULL AND i.outcome IS NULL AND p.admission = 1) AS queued,
              EXISTS (SELECT 1 FROM prompt_queue_control WHERE session_id = s.session_id AND interrupt_id IS NOT NULL)
                  OR EXISTS (SELECT 1 FROM execution_pauses WHERE primary_session_id = s.session_id AND reason = $interrupt) AS held
          FROM json_each($ids) ids CROSS JOIN sessions s ON s.session_id = ids.value
          LEFT JOIN session_prepass_title t ON t.session_id = s.session_id
          LEFT JOIN execution_runs r ON r.session_id = s.session_id AND r.outcome IS NULL
              AND r.queued_after_compaction IS NULL
          ORDER BY ids.key;
          """, row => new SessionSummary(row.Guid("session_id"), row.NullableString("title"), row.NullableGuid("run_id"),
              row.NullableLong("snoozed_until_ms") is long until && until > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                  ? DateTimeOffset.FromUnixTimeMilliseconds(until) : null, row.Long("queued"), row.Bool("held")),
          ("$ids", JsonSerializer.Serialize(page.SessionIds)), ("$interrupt", (int)PauseReason.Interrupted)));

  internal LlmSelection? ReadLatestHumanSelection() => database.Read(ReadLatestHumanSelection);

  private LlmSelection? ReadLatestHumanSelection(SqliteTransaction transaction) => LlmSelectionJson.Read(database.Scalar<string?>(transaction, """
      SELECT COALESCE(r.llm_selection_json, d.llm_selection_json)
      FROM execution_runs r JOIN sessions s ON s.session_id = r.session_id
      LEFT JOIN input_decisions d ON d.session_id = r.session_id AND d.input_id = r.input_id
      WHERE s.kind = $primary
          AND (r.kind = $continuation OR (r.kind = $userInput AND EXISTS (
              SELECT 1 FROM execution_inputs i
              WHERE i.session_id = r.session_id AND i.run_id = r.run_id AND i.input_id = r.input_id
                  AND i.provenance = $human)))
      ORDER BY r.ordinal DESC LIMIT 1;
      """, ("$primary", (int)SessionKind.Primary), ("$continuation", (int)ExecutionRunKind.Continuation),
      ("$userInput", (int)ExecutionRunKind.UserInput), ("$human", (int)InputProvenance.Human)));

  internal SessionRecord? Read(Guid sessionId) => database.Read(transaction => database.QuerySingleOrDefault(transaction,
      """
      SELECT session_id, history_revision, working_directory, kind, parent_session_id, owning_call_id,
          owning_request_id, snoozed_until_ms
      FROM sessions WHERE session_id = $id;
      """, ReadRecord, ("$id", sessionId)));

  internal IReadOnlyList<SnoozedSession> ReadSnoozed(DateTimeOffset now) => database.Read(transaction =>
      database.Query(transaction, """
          SELECT s.session_id, s.snoozed_until_ms, t.title
          FROM sessions s LEFT JOIN session_prepass_title t ON t.session_id = s.session_id
          WHERE s.snoozed_until_ms > $now
          ORDER BY s.snoozed_until_ms, s.session_id;
          """, row => new SnoozedSession(row.Guid("session_id"),
              DateTimeOffset.FromUnixTimeMilliseconds(row.Long("snoozed_until_ms")), row.NullableString("title")),
          ("$now", now.ToUnixTimeMilliseconds())));

  internal void SetSnoozedUntil(Guid sessionId, DateTimeOffset? until) => database.Write(transaction => {
    if (database.Execute(transaction, """
        UPDATE sessions SET snoozed_until_ms = $until WHERE session_id = $session AND kind = $kind;
        """, ("$until", until?.ToUnixTimeMilliseconds()), ("$session", sessionId), ("$kind", (int)SessionKind.Primary)) == 0)
      throw new KeyNotFoundException($"Primary session '{sessionId}' does not exist.");
    return true;
  });

  // All descendants consult the primary's current policy, not a stale copy taken at delegation.
  internal Guid[]? ReadSubagentProviders(Guid sessionId) => database.Read(transaction => {
    string? json = database.QuerySingleOrDefault(transaction, """
        WITH RECURSIVE ancestors (session_id, parent_session_id, subagent_providers_json) AS (
          SELECT session_id, parent_session_id, subagent_providers_json FROM sessions WHERE session_id = $session
          UNION ALL
          SELECT s.session_id, s.parent_session_id, s.subagent_providers_json
          FROM sessions s JOIN ancestors a ON s.session_id = a.parent_session_id
        )
        SELECT subagent_providers_json FROM ancestors WHERE parent_session_id IS NULL;
        """, row => row.NullableString("subagent_providers_json"), ("$session", sessionId));
    return json is null ? null : JsonSerializer.Deserialize<Guid[]>(json);
  });

  internal void SetSubagentProviders(Guid sessionId, Guid[]? connectionIds) => database.Write(transaction => {
    if (database.Execute(transaction, """
        UPDATE sessions SET subagent_providers_json = $providers WHERE session_id = $session AND kind = $kind;
        """, ("$providers", SerializeProviders(connectionIds)), ("$session", sessionId), ("$kind", (int)SessionKind.Primary)) == 0)
      throw new KeyNotFoundException($"Primary session {sessionId} does not exist.");
    return true;
  });

  private static string? SerializeProviders(IReadOnlyList<Guid>? ids) => ids is null ? null : JsonSerializer.Serialize(ids);

  // A helper belongs to the request that launched it, not the latest turn in its parent.
  // Follow continuations back to the last human input claimed by that point in the run.
  internal Guid? ReadOriginatingInput(Guid requestId) => database.Read(transaction =>
      database.QuerySingleOrDefault<Guid?>(transaction, """
          WITH RECURSIVE owners(request_id) AS (
            SELECT $request
            UNION
            SELECT s.owning_request_id FROM owners o
            JOIN execution_requests q ON q.request_id = o.request_id
            JOIN execution_runs r ON r.run_id = q.run_id
            JOIN sessions s ON s.session_id = r.session_id WHERE s.owning_request_id IS NOT NULL
          ), runs(run_id, last_index) AS (
            SELECT r.run_id, q.request_index FROM owners o
            JOIN execution_requests q ON q.request_id = o.request_id
            JOIN execution_runs r ON r.run_id = q.run_id
            JOIN sessions s ON s.session_id = r.session_id WHERE s.kind = $primary
            UNION
            SELECT r.continuation_expected_last_execution_id, NULL FROM runs
            JOIN execution_runs r USING (run_id) WHERE r.continuation_expected_last_execution_id IS NOT NULL
          )
          -- Start from these runs, never scan all input history for a late background call.
          SELECT i.input_id FROM runs CROSS JOIN execution_requests q USING (run_id)
          CROSS JOIN execution_inputs i INDEXED BY execution_inputs_request_order ON i.request_id = q.request_id
          WHERE i.provenance = $human AND (last_index IS NULL OR q.request_index <= last_index)
          ORDER BY i.ordinal DESC LIMIT 1;
          """, row => row.Guid("input_id"), ("$request", requestId), ("$primary", (int)SessionKind.Primary),
          ("$human", (int)InputProvenance.Human)));

  // Resolve only the ancestry of an attributed request; no sessions are opened by this read.
  internal (Guid Id, string? Title)? ReadOwningChat(Guid agentId) => database.Read(transaction =>
      database.QuerySingleOrDefault<(Guid, string?)?>(transaction, """
          WITH RECURSIVE ancestry(id, parent, kind) AS (
            SELECT session_id, parent_session_id, kind FROM sessions WHERE session_id = $agent
            UNION
            SELECT s.session_id, s.parent_session_id, s.kind
            FROM sessions s JOIN ancestry a ON a.parent = s.session_id
          )
          SELECT a.id, t.title FROM ancestry a LEFT JOIN session_prepass_title t ON t.session_id = a.id
          WHERE a.kind = $primary;
          """, row => (row.Guid("id"), row.NullableString("title")), ("$agent", agentId),
          ("$primary", (int)SessionKind.Primary)));

  // Read title and generation state together so a completed attempt is never shown as a placeholder.
  internal (string? Title, bool Generating) ReadAgentTitle(Guid sessionId) => database.Read(transaction =>
      database.QuerySingleOrDefault(transaction, """
        SELECT t.title, EXISTS(SELECT 1 FROM session_prepass_details d
            WHERE d.session_id = s.session_id AND d.category = 'title' AND d.state = 'running') AS generating
        FROM sessions s LEFT JOIN session_prepass_title t ON t.session_id = s.session_id
        WHERE s.session_id = $id;
        """, row => (row.NullableString("title"), row.Bool("generating")), ("$id", sessionId)));

  internal IReadOnlyList<SubagentDiscovery> ReadSubagentDiscoveries(IReadOnlyList<Guid> childIds,
      Func<Guid, ModelBucket> readBucket) => childIds.Count == 0
      ? [] : database.Read(transaction => {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return database.Query(transaction, """
          SELECT s.session_id, s.parent_session_id, t.title, s.completed_working_ms, s.working_time_incomplete,
              r.outcome, r.working_started_at, COALESCE(r.llm_selection_json, d.llm_selection_json) AS selection,
              (SELECT SUM(u.cost_nano_usd) FROM usage_requests u WHERE u.session_id = s.session_id) AS own_cost,
              (SELECT COALESCE(MAX(u.cost_nano_usd IS NULL OR u.problem IS NOT NULL), 0)
                  FROM usage_requests u WHERE u.session_id = s.session_id) AS own_partial
          FROM json_each($ids) ids CROSS JOIN sessions s ON s.session_id = ids.value
          LEFT JOIN session_prepass_title t ON t.session_id = s.session_id
          LEFT JOIN execution_runs r ON r.ordinal = (SELECT ordinal FROM execution_runs
              WHERE session_id = s.session_id ORDER BY ordinal DESC LIMIT 1)
          LEFT JOIN input_decisions d ON d.session_id = r.session_id AND d.input_id = r.input_id
          ORDER BY ids.key;
          """, row => {
            string? title = row.NullableString("title");
            bool incomplete = row.Bool("working_time_incomplete");
            long completed = row.Long("completed_working_ms");
            DateTimeOffset? started = row.NullableTimestamp("working_started_at");
            bool finished = row.NullableInt("outcome") is not null;
            long? elapsed = finished && (!incomplete || completed > 0) ? completed : null;
            if (!finished && started is not null)
              elapsed = completed + Math.Max(0, (long)(now - started.Value).TotalMilliseconds);
            Guid id = row.Guid("session_id");
            return new SubagentDiscovery(id, row.Guid("parent_session_id"), title ?? "Subagent",
                title is null, LlmSelectionJson.Read(row.NullableString("selection"))?.ModelId, elapsed, incomplete,
                ReadCostAmount(row, "own_cost", "own_partial"), readBucket(id));
          }, ("$ids", JsonSerializer.Serialize(childIds)));
      });

  internal SubagentIdentity? FindSubagentByCall(Guid parentId, Guid requestId, string callId) =>
      database.Read(transaction => FindSubagentByCall(transaction, parentId, requestId, callId));

  internal StoredSubagentCall? ReadSubagentCall(Guid parentId, Guid requestId, string callId,
      Func<Guid, ModelBucket?> readLiveBucket) => database.Read<StoredSubagentCall?>(transaction => {
        if (FindSubagentByCall(transaction, parentId, requestId, callId) is not { } child)
          return null;

        // Every bounded child owns one assignment. Its working-time interval covers that run,
        // including waits, but not the parent call's selection and resource cleanup.
        ModelBucket? bucket = readLiveBucket(child.Id);
        bool live = bucket is not null;
        var run = database.QuerySingleOrDefault(transaction, """
            SELECT r.run_id, r.outcome, r.stopping, r.working_started_at, s.history_revision,
                s.completed_working_ms, s.working_time_incomplete
            FROM sessions s LEFT JOIN execution_runs r ON r.session_id = s.session_id
            WHERE s.session_id = $session ORDER BY r.ordinal DESC LIMIT 1;
            """, row => (Id: row.NullableGuid("run_id"), Finished: row.NullableInt("outcome") is not null,
                Stopping: row.NullableLong("stopping") == 1, Revision: row.Long("history_revision"),
                StartedAt: row.NullableTimestamp("working_started_at"), Elapsed: row.Long("completed_working_ms"),
                Incomplete: row.Bool("working_time_incomplete")), ("$session", child.Id));
        LlmSelection? selection = SnapshotReader.ReadLatestSelection(database, transaction, child.Id, run.Id);
        SessionContextUsage? usage = selection is null ? null
            : SnapshotReader.ReadContextUsage(database, transaction, child.Id, run.Revision, run.Id, selection);
        DateTimeOffset? startedAt = live && !run.Finished ? run.StartedAt : null;
        long? elapsed = run.Finished && (!run.Incomplete || run.Elapsed > 0) ? run.Elapsed : null;
        var call = new SubagentCall(child.Id, child.ParentId, child.Title, live && child.TitlePending, live,
            selection?.ModelId, startedAt, elapsed, run.Incomplete, ReadSubagentCost(transaction, child.Id),
            bucket ?? ReadRetainedSubagentBucket(transaction, parentId, requestId, callId), usage, selection?.ContextWindow) {
          PriorElapsedMilliseconds = live && !run.Finished ? run.Elapsed : null
        };
        return new(call, !run.Finished && !run.Stopping ? run.Id : null, run.Revision);
      });

  private ModelBucket? ReadRetainedSubagentBucket(SqliteTransaction transaction, Guid parentId, Guid requestId, string callId) {
    // An exact, indexed owning-call read uses only the bounded argument excerpt, never the task payload.
    string? excerpt = database.Scalar<string?>(transaction, """
        SELECT t.arguments_excerpt FROM execution_tools t JOIN execution_runs r ON r.run_id = t.run_id
        WHERE t.request_id = $request AND t.call_id = $call AND t.name = 'subagent' AND t.started = 1
            AND r.session_id = $parent;
        """, ("$request", requestId), ("$call", callId), ("$parent", parentId));
    if (excerpt is null)
      return null;

    try {
      using JsonDocument arguments = JsonDocument.Parse(excerpt);
      if (arguments.RootElement.ValueKind != JsonValueKind.Object || arguments.RootElement.TryGetProperty("$omitted", out _)
          || !arguments.RootElement.TryGetProperty("bucket", out JsonElement bucket) || bucket.ValueKind != JsonValueKind.String)
        return null;
      return bucket.GetString() switch {
        "small" => ModelBucket.Small,
        "medium" => ModelBucket.Medium,
        "large" => ModelBucket.Large,
        _ => null
      };
    } catch (JsonException) {
      return null;
    }
  }

  private SubagentCost ReadSubagentCost(SqliteTransaction transaction, Guid sessionId) =>
      database.QuerySingleOrDefault(transaction, """
        WITH RECURSIVE tree(id) AS (
          SELECT $session
          UNION ALL
          SELECT child.session_id FROM tree JOIN sessions child ON child.parent_session_id = tree.id
        )
        SELECT SUM(cost_nano_usd) FILTER (WHERE tree.id = $session) AS own_cost,
            SUM(cost_nano_usd) FILTER (WHERE tree.id <> $session) AS descendant_cost,
            SUM(cost_nano_usd) AS total_cost,
            COALESCE(MAX(cost_nano_usd IS NULL OR problem IS NOT NULL) FILTER (WHERE tree.id = $session), 0) AS own_partial,
            COALESCE(MAX(cost_nano_usd IS NULL OR problem IS NOT NULL) FILTER (WHERE tree.id <> $session), 0) AS descendant_partial,
            EXISTS(SELECT 1 FROM sessions WHERE parent_session_id = $session) AS has_descendants
        FROM tree JOIN usage_requests u ON u.session_id = tree.id;
        """, row => {
          SubagentCostAmount own = ReadCostAmount(row, "own_cost", "own_partial");
          SubagentCostAmount descendants = ReadCostAmount(row, "descendant_cost", "descendant_partial");
          const decimal nanoDollarsPerDollar = 1_000_000_000m;
          return new SubagentCost(own, descendants,
              new(row.NullableLong("total_cost") / nanoDollarsPerDollar, own.Partial || descendants.Partial),
              row.Bool("has_descendants"));
        }, ("$session", sessionId))!;

  private static SubagentCostAmount ReadCostAmount(SqliteDataReader row, string cost, string partial) =>
      new(row.NullableLong(cost) / 1_000_000_000m, row.Bool(partial));

  private SubagentIdentity? FindSubagentByCall(SqliteTransaction transaction, Guid parentId, Guid requestId, string callId) {
    var exact = database.QuerySingleOrDefault(transaction, """
        SELECT s.session_id, s.parent_session_id, t.title
        FROM sessions s LEFT JOIN session_prepass_title t ON t.session_id = s.session_id
        WHERE s.parent_session_id = $parent AND s.owning_call_id = $call AND s.owning_request_id = $request;
        """, ReadSubagentIdentity, ("$parent", parentId), ("$call", callId), ("$request", requestId));
    if (exact is not null)
      return exact;

    // A legacy link needs one possible child and one started delegation in unedited history.
    // An edit can erase the competing call while leaving its child record behind.
    var children = database.Query(transaction, """
        SELECT s.session_id, s.parent_session_id, s.owning_request_id, t.title
        FROM sessions p JOIN sessions s ON s.parent_session_id = p.session_id
        LEFT JOIN session_prepass_title t ON t.session_id = s.session_id
        WHERE p.session_id = $parent AND p.history_revision = 0 AND s.owning_call_id = $call
        LIMIT 2;
        """, row => (Child: ReadSubagentIdentity(row), RequestId: row.NullableGuid("owning_request_id")),
        ("$parent", parentId), ("$call", callId));
    if (children.Count != 1 || children[0].RequestId is not null)
      return null;

    List<Guid> requests = database.Query(transaction, """
        SELECT t.request_id FROM execution_tools t JOIN execution_runs r ON r.run_id = t.run_id
        WHERE r.session_id = $parent AND r.history_revision = 0
            AND t.call_id = $call AND t.name = 'subagent' AND t.started = 1
        LIMIT 2;
        """, row => row.Guid("request_id"), ("$parent", parentId), ("$call", callId));
    return requests.Count == 1 && requests[0] == requestId ? children[0].Child : null;
  }

  internal sealed record SubagentIdentity(Guid Id, Guid ParentId, string Title, bool TitlePending);

  private static SubagentIdentity ReadSubagentIdentity(SqliteDataReader row) {
    string? title = row.NullableString("title");
    return new(row.Guid("session_id"), row.Guid("parent_session_id"), title ?? "Subagent", title is null);
  }

  internal bool HasAcceptedInput(Guid sessionId) => database.Read(transaction => database.Scalar<bool>(transaction, """
      SELECT EXISTS(SELECT 1 FROM input_decisions WHERE session_id = $session AND decision = 1);
      """, ("$session", sessionId)));

  // Finished children keep their final title in storage; only subagent records match, because
  // primary titles from other runs are not live addresses for this manager.
  internal IReadOnlyList<Guid> ReadSubagentIdsByTitle(string title) => database.Read(transaction => database.Query(transaction,
      """
      SELECT s.session_id FROM sessions s JOIN session_prepass_title t ON t.session_id = s.session_id
      WHERE s.kind = $kind AND t.title = $title;
      """, row => row.Guid("session_id"), ("$kind", (int)SessionKind.Subagent), ("$title", title)).ToArray());

  internal void SetWorkingDirectory(Guid sessionId, string workingDirectory) => database.Write(transaction => {
    if (database.Execute(transaction, """
        UPDATE sessions SET working_directory = $directory WHERE session_id = $session;
        """, ("$directory", workingDirectory), ("$session", sessionId)) == 0)
      throw new KeyNotFoundException($"Session {sessionId} does not exist.");
    return true;
  });

  private static SessionRecord ReadRecord(SqliteDataReader row)
      => new(row.Guid("session_id"), row.Long("history_revision"), row.NullableString("working_directory"),
          (SessionKind)row.Int("kind"), row.NullableGuid("parent_session_id"), row.NullableString("owning_call_id"),
          row.NullableGuid("owning_request_id"), row.NullableLong("snoozed_until_ms") is long until
              ? DateTimeOffset.FromUnixTimeMilliseconds(until) : null);
}
