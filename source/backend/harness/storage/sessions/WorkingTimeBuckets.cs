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

  internal static SessionWorkingTimeBucket[] Read(Database database, SqliteTransaction transaction, Guid sessionId) {
    string? json = database.Scalar<string?>(transaction,
        "SELECT buckets_json FROM session_working_time_buckets WHERE session_id = $session;", ("$session", sessionId));
    return json is null ? [] : JsonSerializer.Deserialize<SessionWorkingTimeBucket[]>(json)
        ?? throw new InvalidDataException("Stored working-time buckets are invalid.");
  }
}
