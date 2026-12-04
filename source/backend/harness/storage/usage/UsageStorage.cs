using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Urd.Core.Context;
using Urd.Core.Execution;
using Urd.Core.Usage;

namespace Urd.Core.Storage;

// Persists provider usage independently from session history and transcript retention.
internal sealed class UsageStorage(Database database) {
  private const string InterruptedProblem = "Host interrupted before final provider usage.";
  private const long NanoDollarsPerDollar = 1_000_000_000;
  private const int MaximumBreakdown = 64;
  private const int MaximumHistory = 64;
  private const int MaximumRecent = 20;
  private const int MaximumLifetimeBatch = 128;
  private const int TotalsRow = -2;
  private const int BreakdownRow = -1;
  private static readonly UsageTotals EmptyTotals = new(0m, 0, 0, 0, 0);
  private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

  // Post-commit invalidation for the attributed session and, for helpers, its owning primary.
  internal event Action<Guid>? Changed;
  // Invalidate child summary rows at each ancestor whose descendant rollup changed.
  internal event Action<Guid>? DescendantChanged;

  internal void Begin(UsageRequest request) {
    Validate(request);
    string json = Serialize(request);
    long? cost = ToNanoDollars(request.CostUsd);
    var change = database.Write(transaction => {
      int insertedUsageRequestCount = database.Execute(transaction, """
        INSERT INTO usage_requests (
            id, session_id, started_at, finished_at, provider, model, purpose, cost_nano_usd,
            is_estimate, problem, record_json)
        VALUES ($id, $session, $started, $finished, $provider, $model, $purpose, $cost,
            $estimate, $problem, $record)
        ON CONFLICT(id) DO NOTHING;
        """,
          ("$id", request.Id), ("$session", request.SessionId), ("$started", Timestamp(request.StartedAt)),
          ("$finished", request.FinishedAt is DateTimeOffset finished ? Timestamp(finished) : null),
          ("$provider", request.Provider), ("$model", request.Model), ("$purpose", request.Purpose),
          ("$cost", cost), ("$estimate", request.IsEstimate ? 1 : 0), ("$problem", request.Problem),
          ("$record", json));
      if (insertedUsageRequestCount != 0)
        return ReadChange(transaction, request.SessionId);
      if (ReadRequest(transaction, request.Id) != request)
        throw new InvalidOperationException($"Usage request {request.Id} already exists with different data.");
      return null;
    });
    Publish(change);
  }

  internal void Update(UsageRequest request) {
    Validate(request);
    string json = Serialize(request);
    long? cost = ToNanoDollars(request.CostUsd);
    var change = database.Write(transaction => {
      UsageRequest? existing = ReadRequest(transaction, request.Id);
      if (existing is null)
        throw new KeyNotFoundException($"Usage request {request.Id} does not exist.");

      bool isFinished = existing.FinishedAt is not null;
      if (isFinished) {
        if (existing != request)
          throw new InvalidOperationException($"Completed usage request {request.Id} cannot be changed.");
        return null;
      }

      EnsureSameBinding(existing, request);
      int updatedUsageRequestCount = database.Execute(transaction, """
        UPDATE usage_requests SET finished_at = $finished, model = $model, cost_nano_usd = $cost,
            is_estimate = $estimate, problem = $problem, record_json = $record
        WHERE id = $id AND finished_at IS NULL;
        """,
          ("$id", request.Id), ("$finished", request.FinishedAt is DateTimeOffset finished ? Timestamp(finished) : null),
          ("$model", request.Model), ("$cost", cost), ("$estimate", request.IsEstimate ? 1 : 0),
          ("$problem", request.Problem), ("$record", json));
      if (updatedUsageRequestCount != 1)
        throw new InvalidOperationException($"Usage request {request.Id} changed while it was being updated.");
      return TotalsChanged(existing, request) ? ReadChange(transaction, request.SessionId) : null;
    });
    Publish(change);
  }

  private static bool TotalsChanged(UsageRequest prior, UsageRequest next) =>
      prior.CostUsd != next.CostUsd || prior.IsEstimate != next.IsEstimate
      || (prior.FinishedAt is null) != (next.FinishedAt is null)
      || (prior.CostUsd is null || prior.Problem is not null) != (next.CostUsd is null || next.Problem is not null);

  private List<(Guid Session, bool Primary)>? ReadChange(SqliteTransaction transaction, Guid? sessionId) {
    if ((Changed is null && DescendantChanged is null) || sessionId is not Guid id)
      return null;

    return database.Query(transaction, """
      WITH RECURSIVE ancestry(session_id, depth) AS (
        SELECT $session, 0
        UNION ALL
        SELECT s.parent_session_id, a.depth + 1 FROM ancestry a JOIN sessions s USING (session_id)
        WHERE s.parent_session_id IS NOT NULL
      )
      SELECT a.session_id, COALESCE(s.kind = $primary, 0) AS is_primary
      FROM ancestry a LEFT JOIN sessions s USING (session_id) ORDER BY a.depth;
      """, row => (row.Guid("session_id"), row.Bool("is_primary")), ("$session", id), ("$primary", (int)SessionKind.Primary));
  }

  private void Publish(List<(Guid Session, bool Primary)>? change) {
    if (change is null)
      return;
    Changed?.Invoke(change[0].Session);
    for (int index = 1; index < change.Count; index++) {
      var ancestor = change[index];
      if (ancestor.Primary)
        Changed?.Invoke(ancestor.Session);
      DescendantChanged?.Invoke(ancestor.Session);
    }
  }

  internal void RecoverInterrupted() => database.Write(transaction => {
    List<UsageRequest> pending = database.Query(transaction,
        "SELECT record_json FROM usage_requests WHERE finished_at IS NULL;", row => Deserialize(row.String("record_json")));

    DateTimeOffset finishedAt = DateTimeOffset.UtcNow;
    foreach (UsageRequest request in pending) {
      UsageRequest interrupted = request with {
        FinishedAt = finishedAt,
        IsEstimate = true,
        Problem = InterruptedProblem
      };
      database.Execute(transaction, """
        UPDATE usage_requests SET finished_at = $finished, is_estimate = 1, problem = $problem, record_json = $record
        WHERE id = $id AND finished_at IS NULL;
        """,
          ("$id", interrupted.Id), ("$finished", Timestamp(finishedAt)), ("$problem", InterruptedProblem),
          ("$record", Serialize(interrupted)));
    }
    return true;
  });

  internal UsageSummary Read(Guid? sessionId, DateTimeOffset? from, DateTimeOffset? to, bool detail = true) {
    ValidateRange(sessionId, from, to);
    if (!detail && sessionId is Guid lifetime && from is null)
      return database.Read(transaction => new UsageSummary(ReadLifetimeTotals(transaction, lifetime), [], [], []));

    (string where, (string Name, object? Value)[] parameters) = BuildFilter(sessionId, from, to);
    return database.Read(transaction => {
      if (sessionId is Guid id && ReadClosedTotals(transaction, id) is { } closed)
        return SummarizeClosed(closed, from, to);

      bool global = sessionId is null;
      return detail
          ? ReadReport(transaction, global, where, parameters)
          : new UsageSummary(ReadTotals(transaction, TotalsView(global), where, parameters), [], [], []);
    });
  }

  internal IReadOnlyDictionary<Guid, UsageTotals> ReadLifetimeTotals(IReadOnlyList<Guid> sessionIds) {
    ArgumentNullException.ThrowIfNull(sessionIds);
    if (sessionIds.Count > MaximumLifetimeBatch)
      throw new ArgumentOutOfRangeException(nameof(sessionIds), $"At most {MaximumLifetimeBatch} sessions can be read at once.");
    if (sessionIds.Count == 0)
      return new Dictionary<Guid, UsageTotals>();

    // Duplicate IDs must not multiply joined rollup values.
    Guid[] ids = sessionIds.Distinct().ToArray();
    string values = string.Join(", ", ids.Select((_, index) => $"($session{index})"));
    (string Name, object? Value)[] parameters = [.. ids.Select((id, index) => ($"$session{index}", (object?)id)),
      ("$primary", (object?)(int)SessionKind.Primary)];
    return database.Read(transaction => database.Query(transaction, $"""
      WITH requested(session_id) AS (VALUES {values})
      SELECT requested.session_id,
          COALESCE(closed.cost_nano_usd, SUM(rollup.cost_nano_usd), 0) AS cost_nano_usd,
          COALESCE(closed.requests, SUM(rollup.requests), 0) AS requests,
          COALESCE(closed.estimated_requests, SUM(rollup.estimated_requests), 0) AS estimated_requests,
          COALESCE(closed.unknown_requests, SUM(rollup.unknown_requests), 0) AS unknown_requests,
          CASE WHEN closed.session_id IS NOT NULL THEN 0 ELSE COALESCE(SUM(rollup.active_requests), 0) END AS active_requests
      FROM requested
      LEFT JOIN closed_session_usage closed ON closed.session_id = requested.session_id
      LEFT JOIN sessions ON sessions.session_id = requested.session_id
      LEFT JOIN session_usage_rollups rollup ON rollup.session_id = requested.session_id
          AND rollup.descendants <= COALESCE(sessions.kind = $primary, 0)
      GROUP BY requested.session_id;
      """, row => (row.Guid("session_id"), ReadTotals(row)), parameters)
      .ToDictionary(row => row.Item1, row => row.Item2));
  }

  internal UsageTotals ReadLifetimeTotals(SqliteTransaction transaction, Guid sessionId) =>
      database.QuerySingleOrDefault(transaction, """
        SELECT cost_nano_usd, requests, estimated_requests, unknown_requests, 0 AS active_requests
        FROM closed_session_usage WHERE session_id = $session
        UNION ALL
        SELECT COALESCE(SUM(cost_nano_usd), 0), COALESCE(SUM(requests), 0), COALESCE(SUM(estimated_requests), 0),
            COALESCE(SUM(unknown_requests), 0), COALESCE(SUM(active_requests), 0)
        FROM session_usage_rollups WHERE session_id = $session AND descendants <= (
            SELECT EXISTS(SELECT 1 FROM sessions WHERE session_id = $session AND kind = $primary))
        LIMIT 1;
        """, ReadTotals, ("$session", sessionId), ("$primary", (int)SessionKind.Primary))!;

  internal PromptCacheSummary ReadPromptCache(Guid sessionId,
      (ContextStamp Stamp, PromptCacheTotals Totals)? warning = null) {
    if (sessionId == Guid.Empty)
      throw new ArgumentException("Session identity cannot be empty.", nameof(sessionId));

    // Older records lack input provenance. Keep their conservative estimate filter.
    return database.Read(transaction => database.QuerySingleOrDefault(transaction, """
      WITH last_turn AS (
        SELECT run_id FROM execution_runs
        WHERE session_id = $session AND outcome = $completed AND kind IN ($user_input, $continuation)
        ORDER BY ordinal DESC LIMIT 1
      ), eligible AS (
        SELECT json_extract(record_json, '$.executionId') = (SELECT run_id FROM last_turn) AS in_last_turn,
            json_extract(record_json, '$.tokens.inputTokens') AS input_tokens,
            json_extract(record_json, '$.tokens.cachedInputTokens') AS cached_tokens,
            COALESCE(json_extract(record_json, '$.hasMeasuredCacheInput'), is_estimate = 0) AS measured_input
        FROM usage_requests
        WHERE session_id = $session AND purpose = 'conversation' AND finished_at IS NOT NULL
      ), measured AS (
        SELECT *, measured_input = 1 AND typeof(input_tokens) = 'integer' AND input_tokens > 0
            AND typeof(cached_tokens) = 'integer' AND cached_tokens >= 0 AND cached_tokens <= input_tokens AS valid
        FROM eligible
      )
      SELECT EXISTS(SELECT 1 FROM last_turn) AS has_turn,
          EXISTS(SELECT 1 FROM sessions s WHERE s.session_id = $session AND s.history_revision = $warning_revision
              AND (SELECT compaction_id FROM session_compactions
                  WHERE session_id = s.session_id AND history_revision = s.history_revision
                  ORDER BY ordinal DESC LIMIT 1) IS $warning_compaction) AS warning_current,
          COALESCE(SUM(input_tokens) FILTER (WHERE valid), 0) AS session_input,
          COALESCE(SUM(cached_tokens) FILTER (WHERE valid), 0) AS session_cached,
          COUNT(*) FILTER (WHERE valid) AS session_reported,
          COUNT(*) AS session_total,
          COALESCE(SUM(input_tokens) FILTER (WHERE valid AND in_last_turn), 0) AS turn_input,
          COALESCE(SUM(cached_tokens) FILTER (WHERE valid AND in_last_turn), 0) AS turn_cached,
          COUNT(*) FILTER (WHERE valid AND in_last_turn) AS turn_reported,
          COUNT(*) FILTER (WHERE in_last_turn) AS turn_total
      FROM measured;
      """, row => new PromptCacheSummary(
          row.Bool("has_turn") ? new(row.Long("turn_input"), row.Long("turn_cached"),
              row.Long("turn_reported"), row.Long("turn_total")) : null,
          new(row.Long("session_input"), row.Long("session_cached"),
              row.Long("session_reported"), row.Long("session_total")),
          row.Bool("warning_current") ? warning?.Totals : null),
          ("$session", sessionId), ("$completed", (int)ExecutionOutcome.Completed),
          ("$warning_revision", warning?.Stamp.HistoryRevision), ("$warning_compaction", warning?.Stamp.CompactionId),
          ("$user_input", (int)ExecutionRunKind.UserInput), ("$continuation", (int)ExecutionRunKind.Continuation))
        ?? throw new InvalidDataException("Prompt cache totals are missing."));
  }

  private static void Validate(UsageRequest request) {
    ArgumentNullException.ThrowIfNull(request);
    if (request.Id == Guid.Empty || request.ConnectionId == Guid.Empty || request.SessionId == Guid.Empty
        || request.ExecutionId == Guid.Empty)
      throw new ArgumentException("Usage request identities cannot be empty.", nameof(request));
    ArgumentException.ThrowIfNullOrWhiteSpace(request.Provider);
    ArgumentException.ThrowIfNullOrWhiteSpace(request.Model);
    ArgumentException.ThrowIfNullOrWhiteSpace(request.Purpose);
    if (request.FinishedAt is DateTimeOffset finished && finished < request.StartedAt)
      throw new ArgumentException("Usage request cannot finish before it starts.", nameof(request));
    _ = ToNanoDollars(request.CostUsd);
  }

  private static void EnsureSameBinding(UsageRequest existing, UsageRequest updated) {
    if (existing.Id != updated.Id || existing.SessionId != updated.SessionId
        || existing.StartedAt != updated.StartedAt || existing.Provider != updated.Provider
        || existing.Purpose != updated.Purpose || existing.ConnectionId != updated.ConnectionId
        || existing.ExecutionId != updated.ExecutionId)
      throw new InvalidOperationException($"Usage request {updated.Id} cannot change its identity or start binding.");
  }

  private static long? ToNanoDollars(decimal? amount) {
    if (amount is not decimal dollars)
      return null;
    decimal nanoDollars;
    try {
      nanoDollars = dollars * NanoDollarsPerDollar;
    } catch (OverflowException) {
      throw new ArgumentOutOfRangeException(nameof(amount), "Usage cost exceeds the nanodollar storage range.");
    }
    if (nanoDollars != decimal.Truncate(nanoDollars) || nanoDollars < 0 || nanoDollars > long.MaxValue)
      throw new ArgumentOutOfRangeException(nameof(amount), "Usage cost must be exactly representable in nanodollars.");
    return decimal.ToInt64(nanoDollars);
  }

  private static decimal ToDollars(long nanoDollars) => nanoDollars / (decimal)NanoDollarsPerDollar;

  private static string Timestamp(DateTimeOffset value) =>
      value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

  private static string Serialize(UsageRequest request) => JsonSerializer.Serialize(request, JsonOptions);

  private static UsageRequest Deserialize(string json) =>
      JsonSerializer.Deserialize<UsageRequest>(json, JsonOptions)
      ?? throw new InvalidDataException("Stored usage request is empty.");

  private UsageRequest? ReadRequest(SqliteTransaction transaction, Guid id) {
    string? json = database.Scalar<string?>(transaction,
        "SELECT record_json FROM usage_requests WHERE id = $id;", ("$id", id));
    return json is null ? null : Deserialize(json);
  }

  private static void ValidateRange(Guid? sessionId, DateTimeOffset? from, DateTimeOffset? to) {
    if (sessionId == Guid.Empty)
      throw new ArgumentException("Session ID cannot be empty.", nameof(sessionId));
    if (from.HasValue != to.HasValue)
      throw new ArgumentException("Both range endpoints must be supplied together.");
    if (from is DateTimeOffset start && to is DateTimeOffset end) {
      if (end < start)
        throw new ArgumentException("Usage range end must not precede its start.");
      if (sessionId is null && end.UtcTicks - start.UtcTicks > TimeSpan.FromDays(31).Ticks)
        throw new ArgumentException("Global usage reads require a range of at most 31 days.");
    } else if (sessionId is null) {
      throw new ArgumentException("Global usage reads require finite from and to range endpoints.");
    }
  }

  private static (string Where, (string Name, object? Value)[] Parameters) BuildFilter(
      Guid? sessionId, DateTimeOffset? from, DateTimeOffset? to) {
    List<string> conditions = [];
    List<(string Name, object? Value)> parameters = [];
    if (sessionId is Guid id) {
      // A primary owns its whole tree. Other session IDs still select their own ledger rows.
      conditions.Add("""
          session_id IN (
            WITH RECURSIVE helpers(id) AS (
              SELECT child.session_id FROM sessions parent JOIN sessions child ON child.parent_session_id = parent.session_id
              WHERE parent.session_id = $session AND parent.kind = $primary
              UNION ALL
              SELECT child.session_id FROM sessions child JOIN helpers ON child.parent_session_id = helpers.id
            )
            SELECT $session UNION ALL SELECT id FROM helpers
          )
          """);
      parameters.Add(("$session", id));
      parameters.Add(("$primary", (int)SessionKind.Primary));
    }
    if (from is DateTimeOffset start) {
      conditions.Add("started_at >= $from");
      parameters.Add(("$from", Timestamp(start)));
    }
    if (to is DateTimeOffset end) {
      conditions.Add("started_at <= $to");
      parameters.Add(("$to", Timestamp(end)));
    }
    return (conditions.Count == 0 ? string.Empty : "WHERE " + string.Join(" AND ", conditions), [.. parameters]);
  }

  // Closed sessions retain lifetime totals, not data from which partial ranges could be reconstructed.
  private ClosedTotals? ReadClosedTotals(SqliteTransaction transaction, Guid sessionId) => database.QuerySingleOrDefault(transaction, """
      SELECT first_started_at, last_started_at, cost_nano_usd, requests, estimated_requests, unknown_requests,
          0 AS active_requests
      FROM closed_session_usage WHERE session_id = $session;
      """, row => new ClosedTotals(row.Timestamp("first_started_at"), row.Timestamp("last_started_at"), ReadTotals(row)),
      ("$session", sessionId));

  // Any retained request started within the lifetime, so ranges that fully contain it read its totals and
  // ranges that miss it entirely truthfully read zero; a partly overlapping range has no answer at all.
  private static UsageSummary SummarizeClosed(ClosedTotals closed, DateTimeOffset? from, DateTimeOffset? to) {
    bool covered = (from is DateTimeOffset start && start <= closed.FirstStartedAt || from is null)
        && (to is DateTimeOffset end && end >= closed.LastStartedAt || to is null);
    if (covered)
      return new UsageSummary(closed.Totals, [], [], []);

    bool disjoint = from is DateTimeOffset started && started > closed.LastStartedAt
        || to is DateTimeOffset ended && ended < closed.FirstStartedAt;
    return new UsageSummary(new UsageTotals(0m, 0, 0, 0, 0), [], [], [], TotalsComplete: disjoint);
  }

  private sealed record ClosedTotals(DateTimeOffset FirstStartedAt, DateTimeOffset LastStartedAt, UsageTotals Totals);

  private static string TotalsView(bool global) => global ? "global_usage_totals" : "open_usage_totals";

  private UsageTotals ReadTotals(SqliteTransaction transaction, string source, string where,
      (string Name, object? Value)[] parameters) => database.QuerySingleOrDefault(transaction, $"""
      SELECT COALESCE(SUM(cost_nano_usd), 0) AS cost_nano_usd, COALESCE(SUM(requests), 0) AS requests,
          COALESCE(SUM(estimated_requests), 0) AS estimated_requests,
          COALESCE(SUM(unknown_requests), 0) AS unknown_requests,
          COALESCE(SUM(active_requests), 0) AS active_requests
      FROM {source} {where};
      """, ReadTotals, parameters)!;

  private static UsageTotals ReadTotals(SqliteDataReader row) => new(ToDollars(row.Long("cost_nano_usd")),
      row.Long("requests"), row.Long("estimated_requests"), row.Long("unknown_requests"), row.Long("active_requests"));

  private UsageSummary ReadReport(SqliteTransaction transaction, bool global, string where,
      (string Name, object? Value)[] parameters) {
    (long requests, DateTimeOffset? first, DateTimeOffset? last) = ReadReportBounds(transaction, global, where, parameters);
    if (requests == 0)
      return new UsageSummary(EmptyTotals, [], [], []);

    (string Name, object? Value)[] reportParameters = [.. parameters,
      ("$start", Timestamp(first!.Value)), ("$end", Timestamp(last!.Value)),
      ("$bucketCount", Math.Min(MaximumHistory, requests)), ("$maximumBreakdown", MaximumBreakdown)];
    // Roll the ledger up once per occupied bucket and group. Rank across the whole range so every
    // history point uses the same group order and the same definition of Other as the breakdown.
    using SqliteCommand read = database.Command(transaction, $"""
      WITH bucket_groups AS MATERIALIZED (
        SELECT CASE WHEN $bucketCount = 1 OR julianday($end) <= julianday($start) THEN 0
            ELSE MIN($bucketCount - 1, CAST((julianday(started_at) - julianday($start)) * $bucketCount
                / (julianday($end) - julianday($start)) AS INTEGER)) END AS bucket,
            provider, model, purpose, MAX(started_at) AS latest_started_at,
            SUM(cost_nano_usd) AS cost_nano_usd, SUM(requests) AS requests,
            SUM(estimated_requests) AS estimated_requests, SUM(unknown_requests) AS unknown_requests,
            SUM(active_requests) AS active_requests
        FROM {TotalsView(global)} {where}
        GROUP BY bucket, provider, model, purpose
      ), usage_groups AS (
        SELECT provider, model, purpose,
            SUM(cost_nano_usd) AS cost_nano_usd, SUM(requests) AS requests,
            SUM(estimated_requests) AS estimated_requests, SUM(unknown_requests) AS unknown_requests,
            SUM(active_requests) AS active_requests
        FROM bucket_groups GROUP BY provider, model, purpose
      ), ranked AS (
        SELECT *, ROW_NUMBER() OVER (ORDER BY cost_nano_usd DESC, requests DESC,
            provider COLLATE BINARY, model COLLATE BINARY, purpose COLLATE BINARY) AS group_rank,
            COUNT(*) OVER () AS group_count
        FROM usage_groups
      ), display_groups AS MATERIALIZED (
        SELECT *, group_count > $maximumBreakdown AND group_rank >= $maximumBreakdown AS is_other,
            MIN(group_rank, $maximumBreakdown) AS display_rank
        FROM ranked
      ), report_rows AS (
        SELECT {TotalsRow} AS bucket, 0 AS display_rank, NULL AS latest_started_at, NULL AS provider,
            NULL AS model, NULL AS purpose, 0 AS is_other,
            SUM(cost_nano_usd) AS cost_nano_usd, SUM(requests) AS requests,
            SUM(estimated_requests) AS estimated_requests, SUM(unknown_requests) AS unknown_requests,
            SUM(active_requests) AS active_requests
        FROM display_groups
        UNION ALL
        SELECT {BreakdownRow}, display_rank, NULL, CASE WHEN is_other THEN '' ELSE provider END,
            CASE WHEN is_other THEN '' ELSE model END, CASE WHEN is_other THEN '' ELSE purpose END, is_other,
            SUM(cost_nano_usd), SUM(requests), SUM(estimated_requests), SUM(unknown_requests), SUM(active_requests)
        FROM display_groups GROUP BY display_rank
        UNION ALL
        SELECT bucket, display_rank, MAX(latest_started_at), NULL, NULL, NULL, 0,
            SUM(bucket_groups.cost_nano_usd), SUM(bucket_groups.requests), SUM(bucket_groups.estimated_requests),
            SUM(bucket_groups.unknown_requests), SUM(bucket_groups.active_requests)
        FROM bucket_groups JOIN display_groups USING (provider, model, purpose)
        GROUP BY bucket, display_rank
      )
      SELECT *, MAX(latest_started_at) OVER (PARTITION BY bucket) AS bucket_at
      FROM report_rows ORDER BY bucket, display_rank;
      """, reportParameters);

    UsageTotals? totals = null;
    List<UsageBreakdown> breakdown = [];
    List<UsagePoint> history = [];
    int currentBucket = BreakdownRow;
    UsageTotals[] bucketTotals = [];
    DateTimeOffset bucketAt = default;
    void FinishBucket() {
      UsageBreakdown[] groups = breakdown.Select((group, index) => group with { Totals = bucketTotals[index] }).ToArray();
      history.Add(new UsagePoint(bucketAt, SumTotals(groups), groups));
    }

    using (SqliteDataReader reader = read.ExecuteReader()) {
      while (reader.Read()) {
        int bucket = reader.Int("bucket");
        UsageTotals value = ReadTotals(reader);
        if (bucket == TotalsRow) {
          totals = value;
          continue;
        }
        if (bucket == BreakdownRow) {
          breakdown.Add(new UsageBreakdown(reader.String("provider"), reader.String("model"), reader.String("purpose"),
              value, reader.Bool("is_other")));
          continue;
        }
        if (currentBucket != bucket) {
          if (currentBucket >= 0)
            FinishBucket();
          currentBucket = bucket;
          bucketAt = reader.Timestamp("bucket_at");
          bucketTotals = new UsageTotals[breakdown.Count];
          Array.Fill(bucketTotals, EmptyTotals);
        }
        bucketTotals[reader.Int("display_rank") - 1] = value;
      }
    }
    if (currentBucket >= 0)
      FinishBucket();
    return new UsageSummary(totals ?? throw new InvalidDataException("Missing usage report totals."), breakdown, history,
        ReadRecent(transaction, where, parameters));
  }

  private (long Requests, DateTimeOffset? First, DateTimeOffset? Last) ReadReportBounds(SqliteTransaction transaction,
      bool global, string where, (string Name, object? Value)[] parameters) {
    // Open rows each represent one attempt; archived rows may represent several at the same start time.
    string openBounds = $"""
      SELECT COUNT(*) AS requests, MIN(started_at) AS first_started_at, MAX(started_at) AS last_started_at
      FROM usage_requests {where}
      """;
    string sql = global ? $"""
      SELECT SUM(requests) AS requests, MIN(first_started_at) AS first_started_at, MAX(last_started_at) AS last_started_at
      FROM (
        {openBounds}
        UNION ALL
        SELECT COALESCE(SUM(requests), 0), MIN(started_at), MAX(started_at)
        FROM closed_usage_totals {where}
      );
      """ : openBounds;
    return database.QuerySingleOrDefault(transaction, sql, row =>
        (row.Long("requests"), row.NullableTimestamp("first_started_at"), row.NullableTimestamp("last_started_at")), parameters);
  }

  private static UsageTotals SumTotals(IEnumerable<UsageBreakdown> groups) {
    UsageTotals[] totals = groups.Select(group => group.Totals).ToArray();
    return new UsageTotals(totals.Sum(value => value.CostUsd), totals.Sum(value => value.Requests),
        totals.Sum(value => value.EstimatedRequests), totals.Sum(value => value.UnknownRequests),
        totals.Sum(value => value.ActiveRequests));
  }

  private List<UsageRequest> ReadRecent(SqliteTransaction transaction, string where,
      (string Name, object? Value)[] parameters) => database.Query(transaction, $"""
      SELECT record_json FROM usage_requests {where}
      ORDER BY started_at DESC, id DESC LIMIT {MaximumRecent};
      """, row => Deserialize(row.String("record_json")), parameters);
}
