using Microsoft.Data.Sqlite;
using Urd.Core.Execution;
using Urd.Core.Sessions;

namespace Urd.Core.Storage;

// Retains exact Interrupt decisions and the immutable first execution generation of an admitted input.
internal sealed class SessionOperationStorage(Database database) {
  internal const string Schema = """
      CREATE TABLE session_operation_interrupts (
          session_id TEXT NOT NULL REFERENCES sessions(session_id) ON DELETE CASCADE,
          kind INTEGER NOT NULL CHECK (kind BETWEEN 0 AND 3),
          operation_id TEXT NOT NULL,
          status INTEGER NOT NULL CHECK (status BETWEEN 0 AND 2),
          run_id TEXT,
          interrupt_id TEXT,
          CHECK ((status = 1 AND interrupt_id IS NOT NULL) OR (status <> 1 AND run_id IS NULL AND interrupt_id IS NULL)),
          PRIMARY KEY (session_id, kind, operation_id)
      ) STRICT, WITHOUT ROWID;
      CREATE TABLE session_input_generations (
          session_id TEXT NOT NULL REFERENCES sessions(session_id) ON DELETE CASCADE,
          kind INTEGER NOT NULL CHECK (kind IN (0, 2, 3)),
          operation_id TEXT NOT NULL,
          run_id TEXT NOT NULL,
          resume_operation_id TEXT,
          PRIMARY KEY (session_id, kind, operation_id)
      ) STRICT, WITHOUT ROWID;
      CREATE TABLE prompt_queue_resumes (
          session_id TEXT NOT NULL REFERENCES sessions(session_id) ON DELETE CASCADE,
          operation_id TEXT NOT NULL,
          interrupt_id TEXT NOT NULL,
          status INTEGER NOT NULL CHECK (status IN (0, 1)),
          PRIMARY KEY (session_id, operation_id)
      ) STRICT, WITHOUT ROWID;
      CREATE TABLE prompt_queue_control (
          session_id TEXT PRIMARY KEY NOT NULL REFERENCES sessions(session_id) ON DELETE CASCADE,
          interrupt_id TEXT,
          release_id TEXT,
          release_prompt_ids TEXT,
          CHECK ((interrupt_id IS NOT NULL AND release_id IS NULL AND release_prompt_ids IS NULL)
              OR (interrupt_id IS NULL AND release_id IS NOT NULL AND release_prompt_ids IS NOT NULL
                  AND json_valid(release_prompt_ids) = 1))
      ) STRICT, WITHOUT ROWID;
      """;

  internal OperationInterruptReceipt? ReadInterrupt(Guid sessionId, SessionOperation operation) =>
      database.Read(transaction => ReadInterrupt(transaction, sessionId, operation));

  internal OperationInterruptReceipt? ReadInterrupt(SqliteTransaction transaction, Guid sessionId, SessionOperation operation) =>
      database.QuerySingleOrDefault(transaction, """
        SELECT status, run_id, interrupt_id FROM session_operation_interrupts
        WHERE session_id = $session AND kind = $kind AND operation_id = $operation;
        """, row => new OperationInterruptReceipt(operation.Id, (OperationInterruptStatus)row.Int("status"),
          row.NullableGuid("run_id"), row.NullableGuid("interrupt_id")), Parameters(sessionId, operation));

  internal bool IsPrevented(SqliteTransaction transaction, Guid sessionId, SessionOperation operation) =>
      ReadInterrupt(transaction, sessionId, operation)?.Status == OperationInterruptStatus.Prevented;

  internal OperationInterruptReceipt SaveInterrupt(Guid sessionId, SessionOperation operation,
      OperationInterruptStatus status, Guid? run = null, Guid? interruptId = null) => database.Write(transaction =>
        SaveInterrupt(transaction, sessionId, operation, status, run, interruptId));

  internal OperationInterruptReceipt SaveInterrupt(SqliteTransaction transaction, Guid sessionId, SessionOperation operation,
      OperationInterruptStatus status, Guid? run = null, Guid? interruptId = null) {
    database.Execute(transaction, """
      INSERT INTO session_operation_interrupts (session_id, kind, operation_id, status, run_id, interrupt_id)
      VALUES ($session, $kind, $operation, $status, $run, $interrupt);
      """, Parameters(sessionId, operation, ("$status", (int)status), ("$run", run), ("$interrupt", interruptId)));
    return new(operation.Id, status, run, interruptId);
  }

  internal OperationExecution? ReadExecution(Guid sessionId, SessionOperation operation) => database.Read(transaction =>
    operation.Kind == SessionOperationKind.Continuation
        ? database.QuerySingleOrDefault<OperationExecution?>(transaction, """
            SELECT r.run_id, receipt.operation_id AS generation FROM execution_resume_receipts receipt
            JOIN execution_runs r ON r.run_id = receipt.run_id
            WHERE r.session_id = $session AND receipt.operation_id = $operation
            UNION ALL
            SELECT run_id, NULL FROM execution_runs WHERE session_id = $session AND run_id = $operation AND kind = $continuation;
            """, ReadExecution, ("$session", sessionId), ("$operation", operation.Id),
              ("$continuation", (int)ExecutionRunKind.Continuation))
        : database.QuerySingleOrDefault<OperationExecution?>(transaction, """
            SELECT run_id, resume_operation_id AS generation FROM session_input_generations
            WHERE session_id = $session AND kind = $kind AND operation_id = $operation;
            """, ReadExecution, Parameters(sessionId, operation)));

  private static OperationExecution? ReadExecution(SqliteDataReader row) => new(row.Guid("run_id"), row.NullableGuid("generation"));

  internal void RecordInput(SqliteTransaction transaction, Guid sessionId, SessionOperation operation,
      Guid executionId, Guid? generation) => database.Execute(transaction, """
        INSERT INTO session_input_generations (session_id, kind, operation_id, run_id, resume_operation_id)
        VALUES ($session, $kind, $operation, $run, $generation)
        ON CONFLICT (session_id, kind, operation_id) DO NOTHING;
        """, Parameters(sessionId, operation, ("$run", executionId), ("$generation", generation)));

  internal OperationInterruptReceipt? PreventCompactionHandoff(Guid sessionId, SessionOperation operation, Guid executionId) =>
      database.Write<OperationInterruptReceipt?>(transaction => {
        int cancelled = database.Execute(transaction, """
          UPDATE execution_runs SET outcome = $cancelled, queued_after_compaction = NULL
          WHERE session_id = $session AND run_id = $run AND queued_after_compaction IS NOT NULL AND outcome IS NULL;
          """, ("$session", sessionId), ("$run", executionId), ("$cancelled", (int)ExecutionOutcome.Cancelled));
        if (cancelled == 0)
          return null;
        database.Execute(transaction, """
          UPDATE execution_inputs SET outcome = $cancelled, not_sent = 1
          WHERE session_id = $session AND run_id = $run AND request_id IS NULL AND outcome IS NULL;
          """, ("$session", sessionId), ("$run", executionId), ("$cancelled", (int)ExecutionOutcome.Cancelled));
        return SaveInterrupt(transaction, sessionId, operation, OperationInterruptStatus.Prevented);
      });

  internal void ClearQueueControl(SqliteTransaction transaction, Guid sessionId) =>
      database.Execute(transaction, "DELETE FROM prompt_queue_control WHERE session_id = $session;", ("$session", sessionId));

  internal Guid? ReadQueueHold(Guid sessionId) => database.Read(transaction => ReadQueueHold(transaction, sessionId));

  internal Guid? ReadQueueHold(SqliteTransaction transaction, Guid sessionId) => database.QuerySingleOrDefault<Guid?>(transaction,
      "SELECT interrupt_id FROM prompt_queue_control WHERE session_id = $session;",
      row => row.NullableGuid("interrupt_id"), ("$session", sessionId));

  internal OperationInterruptReceipt HoldQueue(Guid sessionId, SessionOperation operation) => database.Write(transaction =>
      SaveInterrupt(transaction, sessionId, operation, OperationInterruptStatus.Requested,
          interruptId: HoldQueue(transaction, sessionId)));

  internal Guid HoldQueue(SqliteTransaction transaction, Guid sessionId) {
    if (ReadQueueHold(transaction, sessionId) is { } held)
      return held;
    Guid interruptId = Guid.NewGuid();
    database.Execute(transaction, """
      INSERT INTO prompt_queue_control (session_id, interrupt_id) VALUES ($session, $interrupt)
      ON CONFLICT (session_id) DO UPDATE SET interrupt_id = excluded.interrupt_id,
          release_id = NULL, release_prompt_ids = NULL;
      """, ("$session", sessionId), ("$interrupt", interruptId));
    return interruptId;
  }

  // A prompt already admitted to another generation may return to the queue ahead of the
  // released entries. An ordinal watermark alone would let an old release claim that prompt.
  private const string WaitingReleasedPrompt = """
      EXISTS (SELECT 1 FROM json_each(c.release_prompt_ids) released JOIN prompt_queue p
          ON p.session_id = c.session_id AND p.input_id = released.value WHERE p.admission = 0)
      """;

  internal Guid? ReadInterruptibleQueueResume(Guid sessionId, Guid? runId, Guid? generation) =>
      database.Read(transaction => database.QuerySingleOrDefault<Guid?>(transaction, $"""
        SELECT c.release_id FROM prompt_queue_control c
        LEFT JOIN session_input_generations i ON i.session_id = c.session_id AND i.operation_id = c.release_id
            AND i.kind = $kind
        WHERE c.session_id = $session AND c.release_id IS NOT NULL
            AND ((i.run_id IS NULL AND {WaitingReleasedPrompt})
              OR (i.run_id = $run AND i.resume_operation_id IS $generation));
        """, row => row.Guid("release_id"), ("$session", sessionId), ("$run", runId), ("$generation", generation),
            ("$kind", (int)SessionOperationKind.QueueResume)));

  internal PromptQueueResumeReceipt? ReadQueueResume(Guid sessionId, Guid operationId) =>
      database.Read(transaction => ReadQueueResume(transaction, sessionId, operationId));

  private PromptQueueResumeReceipt? ReadQueueResume(SqliteTransaction transaction, Guid sessionId, Guid operationId) =>
      database.QuerySingleOrDefault(transaction, """
        SELECT interrupt_id, status FROM prompt_queue_resumes WHERE session_id = $session AND operation_id = $operation;
        """, row => new PromptQueueResumeReceipt(operationId, row.Guid("interrupt_id"), (PromptQueueResumeStatus)row.Int("status")),
        ("$session", sessionId), ("$operation", operationId));

  internal (PromptQueueResumeReceipt Receipt, bool Released) ReleaseQueue(Guid sessionId, Guid interruptId, Guid operationId,
      bool canRelease) => database.Write(transaction => {
    if (ReadQueueResume(transaction, sessionId, operationId) is { } retained) {
      if (retained.InterruptId != interruptId)
        throw new UserMessageConflictException(operationId);
      return (retained, false);
    }
    var operation = new SessionOperation(SessionOperationKind.QueueResume, operationId);
    bool released = canRelease && ReadQueueHold(transaction, sessionId) == interruptId
        && !IsPrevented(transaction, sessionId, operation);
    var status = released ? PromptQueueResumeStatus.Released : PromptQueueResumeStatus.Stale;
    database.Execute(transaction, """
      INSERT INTO prompt_queue_resumes (session_id, operation_id, interrupt_id, status)
      VALUES ($session, $operation, $interrupt, $status);
      """, ("$session", sessionId), ("$operation", operationId), ("$interrupt", interruptId), ("$status", (int)status));
    if (released) {
      string? waiting = database.Scalar<string?>(transaction, """
        SELECT json_group_array(input_id) FROM prompt_queue
        WHERE session_id = $session AND admission = 0 HAVING COUNT(*) > 0;
        """, ("$session", sessionId));
      if (waiting is null)
        ClearQueueControl(transaction, sessionId);
      else
        database.Execute(transaction, """
          UPDATE prompt_queue_control SET interrupt_id = NULL, release_id = $operation, release_prompt_ids = $waiting
          WHERE session_id = $session;
          """, ("$session", sessionId), ("$operation", operationId), ("$waiting", waiting));
    }
    return (new PromptQueueResumeReceipt(operationId, interruptId, status), released);
  });

  internal void RecordPromptDispatch(SqliteTransaction transaction, Guid sessionId, Guid submissionId,
      Guid executionId, Guid? generation) {
    RecordInput(transaction, sessionId, new(SessionOperationKind.Prompt, submissionId), executionId, generation);
    // Bind the release to its first admitted generation without losing its captured membership:
    // restart must hold any captured prompts still waiting, even after a partial dispatch.
    Guid? releaseId = database.QuerySingleOrDefault<Guid?>(transaction, """
      SELECT release_id FROM prompt_queue_control WHERE session_id = $session AND release_id IS NOT NULL
          AND EXISTS (SELECT 1 FROM json_each(release_prompt_ids) WHERE value = $input);
      """, row => row.NullableGuid("release_id"), ("$session", sessionId), ("$input", submissionId));
    if (releaseId is { } release)
      RecordInput(transaction, sessionId, new(SessionOperationKind.QueueResume, release), executionId, generation);
  }

  // A release waiting for dispatch has no live owner after host restart. Keep its remaining
  // entries held under a fresh checkpoint; never let old release commands address new work.
  internal static void RevokeReleasedQueues(Database database, SqliteTransaction transaction) {
    Guid[] held = database.Query(transaction, $"""
      SELECT c.session_id FROM prompt_queue_control c WHERE c.release_id IS NOT NULL AND {WaitingReleasedPrompt};
      """, row => row.Guid("session_id")).ToArray();
    var operations = new SessionOperationStorage(database);
    foreach (Guid sessionId in held)
      operations.HoldQueue(transaction, sessionId);
    database.Execute(transaction, "DELETE FROM prompt_queue_control WHERE release_id IS NOT NULL;");
  }

  private static (string, object?)[] Parameters(Guid sessionId, SessionOperation operation,
      params (string, object?)[] additional) => [("$session", sessionId), ("$kind", (int)operation.Kind), ("$operation", operation.Id), ..additional];
}

internal readonly record struct OperationExecution(Guid Id, Guid? Generation);
