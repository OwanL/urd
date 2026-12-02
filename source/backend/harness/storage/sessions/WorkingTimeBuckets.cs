using System.Text.Json;
using Microsoft.Data.Sqlite;
using Urd.Core.Execution;
using Urd.Core.Sessions;

namespace Urd.Core.Storage;

// Stores only measured, disjoint intervals. Legacy elapsed time remains unattributed.
internal static class WorkingTimeBuckets {
  internal static void Add(Database database, SqliteTransaction transaction, Guid sessionId, WorkingTimeCheckpoint checkpoint) {
    if (checkpoint.Milliseconds < 0 || checkpoint.Buckets.Any(bucket => bucket.Milliseconds < 0)
        || checkpoint.Buckets.Sum(bucket => bucket.Milliseconds) != checkpoint.Milliseconds)
      throw new ArgumentException("Working-time buckets must add up to the checkpoint duration.", nameof(checkpoint));

    SessionWorkingTimeBucket[] buckets = Read(database, transaction, sessionId)
        .Concat(checkpoint.Buckets)
        .GroupBy(bucket => (bucket.Category, bucket.Kind, bucket.Overlap))
        .Select(group => new SessionWorkingTimeBucket(group.Key.Category, group.Key.Kind, group.Key.Overlap,
            group.Sum(bucket => bucket.Milliseconds)))
        .Where(bucket => bucket.Milliseconds > 0)
        .ToArray();
    database.Execute(transaction, """
        INSERT INTO session_working_time_buckets (session_id, buckets_json) VALUES ($session, $buckets)
        ON CONFLICT(session_id) DO UPDATE SET buckets_json = excluded.buckets_json;
        """, ("$session", sessionId), ("$buckets", JsonSerializer.Serialize(buckets)));
  }

  internal static SessionWorkingTimeBucket[] Read(Database database, SqliteTransaction transaction, Guid sessionId) =>
      Deserialize(database.Scalar<string?>(transaction,
          "SELECT buckets_json FROM session_working_time_buckets WHERE session_id = $session;", ("$session", sessionId)));

  // Accumulate across agents, not across wall-clock intervals. The root never contributes to this total.
  internal static SessionWorkingTime? ReadAgentTime(Database database, SqliteTransaction transaction, Guid sessionId,
      Func<Guid, Guid, WorkingTimeCheckpoint?>? sample, CancellationToken cancellation) {
    using SqliteCommand command = database.Command(transaction, """
        WITH RECURSIVE descendants(id) AS (
          SELECT session_id FROM sessions WHERE parent_session_id = $session
          UNION ALL
          SELECT s.session_id FROM descendants d JOIN sessions s ON s.parent_session_id = d.id
        )
        SELECT s.session_id, s.completed_working_ms, s.working_time_incomplete, b.buckets_json, r.run_id
        FROM descendants d JOIN sessions s ON s.session_id = d.id
        LEFT JOIN session_working_time_buckets b ON b.session_id = d.id
        LEFT JOIN execution_runs r ON $live AND r.session_id = d.id AND r.outcome IS NULL
            AND r.queued_after_compaction IS NULL AND r.working_started_at IS NOT NULL
        WHERE s.completed_working_ms > 0 OR s.working_time_incomplete OR r.run_id IS NOT NULL;
        """, ("$session", sessionId), ("$live", sample is not null));
    using SqliteDataReader reader = command.ExecuteReader();
    var totals = new Dictionary<(SessionWorkingTimeCategory Category, string? Kind, bool? Overlap), long>();
    long total = 0;
    bool incomplete = false;
    while (reader.Read()) {
      cancellation.ThrowIfCancellationRequested();
      long completed = reader.Long("completed_working_ms");
      incomplete |= reader.Bool("working_time_incomplete");
      total += completed;
      long unattributed = completed;
      foreach (SessionWorkingTimeBucket bucket in Deserialize(reader.NullableString("buckets_json"))) {
        Add(bucket);
        unattributed -= bucket.Milliseconds;
      }
      if (unattributed < 0)
        throw new InvalidDataException("Stored working-time buckets exceed the completed total.");
      if (unattributed > 0)
        Add(new(SessionWorkingTimeCategory.Unattributed, null, null, unattributed));
      if (reader.NullableGuid("run_id") is not { } run || sample?.Invoke(reader.Guid("session_id"), run) is not { } live)
        continue;
      total += live.Milliseconds;
      foreach (SessionWorkingTimeBucket bucket in live.Buckets)
        Add(bucket);
    }
    if (total == 0 && !incomplete)
      return null;
    var buckets = totals.Select(entry => new SessionWorkingTimeBucket(entry.Key.Category, entry.Key.Kind,
        entry.Key.Overlap, entry.Value)).ToArray();
    return new(total, StartedAt: null, incomplete, new(buckets, Active: null));

    void Add(SessionWorkingTimeBucket bucket) {
      var key = (bucket.Category, bucket.Kind, bucket.Overlap);
      totals[key] = totals.GetValueOrDefault(key) + bucket.Milliseconds;
    }
  }

  private static SessionWorkingTimeBucket[] Deserialize(string? json) =>
      json is null ? [] : JsonSerializer.Deserialize<SessionWorkingTimeBucket[]>(json)
          ?? throw new InvalidDataException("Stored working-time buckets are invalid.");
}
