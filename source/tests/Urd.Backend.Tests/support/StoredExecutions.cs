using Urd.Core.Execution;
using Urd.Core.Storage;

namespace Urd.Backend.Tests.Support;

// Creates requests and reads persisted execution and request rows in storage tests.
internal static class StoredExecutions {
  internal static LlmRequest? CreateNextRequest(this SessionExecutionStorage storage, ExecutionIdentity execution) =>
      storage.CreateRequest(execution, Guid.NewGuid(), question: null)?.Prepare();

  internal static List<StoredExecution> Read(TemporaryDatabase database) => database.ReadRows(
      "SELECT session_id, run_id, input_id, stopping, outcome, ordinal FROM execution_runs ORDER BY ordinal;",
      row => new StoredExecution(Guid.Parse(row.GetString(0)), Guid.Parse(row.GetString(1)),
          Guid.Parse(row.GetString(2)), row.GetInt64(3) != 0,
          row.IsDBNull(4) ? null : (ExecutionOutcome)row.GetInt64(4), row.GetInt64(5)));

  internal static long? ReadWorkingMilliseconds(TemporaryDatabase database, Guid runId) => database.ReadRows(
      "SELECT run_id, working_ms FROM execution_runs;",
      row => (RunId: Guid.Parse(row.GetString(0)), Milliseconds: row.IsDBNull(1) ? (long?)null : row.GetInt64(1)))
        .Single(row => row.RunId == runId).Milliseconds;

  internal static List<StoredRequest> ReadRequests(TemporaryDatabase database) => database.ReadRows(
      "SELECT request_id, run_id, outcome, error FROM execution_requests ORDER BY run_id;",
      row => new StoredRequest(Guid.Parse(row.GetString(0)), Guid.Parse(row.GetString(1)),
          row.IsDBNull(2) ? null : (ExecutionOutcome)row.GetInt64(2),
          row.IsDBNull(3) ? null : row.GetString(3)));
}

// Persisted execution row: identity, Stop request plus retained settlement, if settled.
internal sealed record StoredExecution(Guid SessionId, Guid ExecutionId, Guid SubmissionId, bool Stopping,
    ExecutionOutcome? Outcome, long Ordinal);

// Persisted request row: identity, retained outcome and failure detail, once completed.
internal sealed record StoredRequest(Guid RequestId, Guid ExecutionId, ExecutionOutcome? Outcome, string? Error);
