using Microsoft.Data.Sqlite;
using Urd.Core.Compaction;
using Urd.Core.Execution;
using Urd.Core.Providers;
using Urd.Core.Sessions;

namespace Urd.Core.Storage;

// Serializes explicit user resume with registering a drained provider admission. SQLite owns
// the checkpoint; the in-process signals only wake requests that still have a live stack.
internal sealed class ExecutionPauseStorage(Database database) {
  private readonly Lock gate = new();
  private readonly Dictionary<Guid, List<PauseWait>> live = [];

  // The parent call is the durable ownership edge. Never recreate an assignment or run its tool.
  internal const string ChildEdges = """
      JOIN execution_tools tool ON tool.run_id = parent.run_id AND tool.started = 1 AND tool.result_json IS NULL
      JOIN sessions child ON child.parent_session_id = parent.session_id
          AND child.owning_request_id = tool.request_id AND child.owning_call_id = tool.call_id
      JOIN execution_runs r ON r.session_id = child.session_id AND r.queued_after_compaction IS NULL
      """;

  internal static readonly string PausedTree = $"""
      WITH RECURSIVE tree(run_id, session_id) AS (
          SELECT r.run_id, r.session_id FROM execution_runs r
          WHERE r.outcome IS NULL AND r.stopping = 0 AND r.queued_after_compaction IS NULL
              AND r.session_id IN (SELECT primary_session_id FROM execution_pauses)
          UNION ALL
          SELECT r.run_id, r.session_id FROM tree parent {ChildEdges}
          WHERE r.outcome IS NULL AND r.stopping = 0
      )
      """;

  internal PauseWait Register(ExecutionIdentity identity, PauseCause cause, string purpose) {
    lock (gate) {
      PauseWait wait = database.Write(transaction => {
        var notice = new PauseWait(Guid.NewGuid(), FindPrimary(transaction, identity.SessionId));
        if (database.Execute(transaction, $"""
          INSERT INTO execution_pauses (pause_id, primary_session_id, run_id, reason, provider_id, provider_name, purpose, stream_timeout)
          SELECT $pause, $primary, r.run_id, $reason, $provider, $name, $purpose, $timeout
          FROM execution_runs r JOIN sessions s ON s.session_id = r.session_id
          WHERE r.session_id = $session AND r.run_id = $run AND {ExecutionSql.CurrentRunCondition};
          """, ExecutionSql.Parameters(identity, ("$pause", notice.Id), ("$primary", notice.PrimaryId),
            ("$reason", (int)cause.Reason), ("$provider", cause.ProviderId), ("$name", cause.ProviderName),
            ("$purpose", purpose), ("$timeout", (int?)cause.StreamTimeout))) != 1)
          throw new OperationCanceledException("The execution no longer owns the provider wait.");
        return notice;
      });
      if (!live.TryGetValue(wait.PrimaryId, out var waits)) {
        waits = [];
        live.Add(wait.PrimaryId, waits);
      }
      waits.Add(wait);
      return wait;
    }
  }

  internal void Release(PauseWait wait, bool preserve) {
    lock (gate) {
      if (!live.TryGetValue(wait.PrimaryId, out var waits) || !waits.Remove(wait))
        return; // Explicit resume already removed the durable checkpoint and detached this signal.
      if (waits.Count == 0)
        live.Remove(wait.PrimaryId);
      if (!preserve)
        database.Write(transaction => database.Execute(transaction,
            "DELETE FROM execution_pauses WHERE pause_id = $pause;", ("$pause", wait.Id)));
    }
  }

  internal (T Receipt, bool New, bool Resumed, RecoveredExecution? Recovery) Admit<T>(Guid primaryId, bool ownExecution,
      Func<SqliteTransaction, RecoveredExecution?, bool, (T Receipt, bool New)> admit) {
    lock (gate) {
      var result = database.Write(transaction => {
        bool paused = database.Scalar<bool>(transaction, """
          SELECT EXISTS (SELECT 1 FROM execution_pauses WHERE primary_session_id = $primary);
          """, ("$primary", primaryId));
        RecoveredExecution? cold = paused && !ownExecution ? ReadExecution(transaction, primaryId) : null;
        var (receipt, accepted) = admit(transaction, cold, paused);
        bool resume = paused && accepted && (ownExecution || cold is not null);
        if (resume) {
          database.Execute(transaction, $"""
            {PausedTree}
            UPDATE execution_runs SET working_started_at = COALESCE(working_started_at, $started)
            WHERE run_id IN (SELECT run_id FROM tree) AND session_id IN (
              WITH RECURSIVE descendants(id) AS (
                SELECT $primary UNION ALL SELECT s.session_id FROM sessions s JOIN descendants d ON s.parent_session_id = d.id
              ) SELECT id FROM descendants
            );
            DELETE FROM execution_pauses WHERE primary_session_id = $primary;
            """, ("$primary", primaryId), ("$started", StorageText.UtcTimestamp()));
        }
        return (receipt, accepted, resume, resume ? cold : null);
      });
      if (result.resume && live.Remove(primaryId, out var waits)) {
        foreach (PauseWait wait in waits)
          wait.Resume.TrySetResult();
      }
      return result;
    }
  }

  internal SessionPause[] ReadNotices(Guid sessionId) => database.Read(transaction => database.Query(transaction, """
      SELECT p.reason, p.provider_id, p.stream_timeout, MAX(p.provider_name) AS provider_name, COUNT(DISTINCT r.session_id) AS agents
      FROM execution_pauses p JOIN execution_runs r ON r.run_id = p.run_id
      WHERE p.primary_session_id = $session OR r.session_id = $session
      GROUP BY p.reason, p.provider_id, p.stream_timeout ORDER BY p.reason, p.provider_id, p.stream_timeout;
      """, row => new SessionPause((PauseReason)row.Int("reason"), row.NullableGuid("provider_id"),
        row.NullableString("provider_name"), row.Int("agents"), (StreamTimeout?)row.NullableInt("stream_timeout")),
        ("$session", sessionId)).ToArray());

  internal InterruptControl? ReadInterrupt(ExecutionIdentity run) => database.Read(transaction => ReadInterrupt(transaction, run));

  internal InterruptControl? ReadInterrupt(SqliteTransaction transaction, ExecutionIdentity run) =>
      database.QuerySingleOrDefault<InterruptControl?>(transaction, """
        SELECT p.pause_id, p.resume_operation_id FROM execution_pauses p JOIN execution_runs r ON r.run_id = p.run_id
        WHERE p.run_id = $run AND r.session_id = $session AND r.history_revision = $revision AND p.reason = $reason;
        """, row => new InterruptControl(row.Guid("pause_id"), row.NullableGuid("resume_operation_id")),
        ExecutionSql.Parameters(run, ("$reason", (int)PauseReason.Interrupted)));

  internal (Guid? OperationId, RecoveredExecution? Recovery) ApplyPendingResume(ExecutionIdentity run) {
    var (operationId, _, _, recovery) = Admit(run.SessionId, ownExecution: false, (transaction, cold, _) => {
      Guid? pending = cold?.Id == run.ExecutionId ? ReadInterrupt(transaction, run)?.PendingResumeOperationId : null;
      return (pending, pending is not null);
    });
    return (operationId, recovery);
  }

  internal bool SupersedeResume(ExecutionIdentity run, InterruptControl expected, Guid newInterruptId,
      SessionOperation? operation = null) => database.Write(transaction => {
    if (database.Execute(transaction, """
        UPDATE execution_pauses SET pause_id = $next, resume_operation_id = NULL
        WHERE pause_id = $interrupt AND resume_operation_id = $resume;
        """, ("$next", newInterruptId), ("$interrupt", expected.Id), ("$resume", expected.PendingResumeOperationId)) != 1)
      return false;
    if (operation is { } addressed)
      new SessionOperationStorage(database).SaveInterrupt(transaction, run.SessionId, addressed,
          OperationInterruptStatus.Requested, run.ExecutionId, newInterruptId);
    return true;
  });

  // A saved receipt remains readable after restart, but pending intent cannot start a driver
  // across a host boundary. A fresh Resume must address the new checkpoint identity.
  internal static void RevokePendingResumes(Database database, SqliteTransaction transaction) {
    Guid[] paused = database.Query(transaction, """
      SELECT pause_id FROM execution_pauses WHERE resume_operation_id IS NOT NULL;
      """, row => row.Guid("pause_id")).ToArray();
    foreach (Guid checkpoint in paused)
      database.Execute(transaction, """
        UPDATE execution_pauses SET pause_id = $next, resume_operation_id = NULL WHERE pause_id = $interrupt;
        """, ("$next", Guid.NewGuid()), ("$interrupt", checkpoint));
  }

  internal RecoveredExecution? ReadExecution(Guid sessionId) => database.Read(transaction => ReadExecution(transaction, sessionId));

  private RecoveredExecution? ReadExecution(SqliteTransaction transaction, Guid sessionId) =>
      database.QuerySingleOrDefault(transaction, """
        SELECT r.run_id, r.history_revision, r.kind, r.compaction_focus,
            COALESCE(r.llm_selection_json, d.llm_selection_json) AS selection
        FROM execution_runs r LEFT JOIN input_decisions d ON d.session_id = r.session_id AND d.input_id = r.input_id
        WHERE r.session_id = $session AND r.outcome IS NULL AND r.stopping = 0 AND r.queued_after_compaction IS NULL;
        """, ReadRecovered,
        ("$session", sessionId));

  private static RecoveredExecution ReadRecovered(SqliteDataReader row) {
    Guid id = row.Guid("run_id");
    long revision = row.Long("history_revision");
    var selection = LlmSelectionJson.Read(row.String("selection"))!;
    ManualCompactionRequest? compaction = row.Int("kind") == (int)ExecutionRunKind.Compaction
        ? new(id, revision, selection, row.NullableString("compaction_focus")) : null;
    return new(id, selection, compaction);
  }

  internal IReadOnlyList<RecoveredDelegation> ReadDelegations(ExecutionIdentity identity) => database.Read(transaction =>
      database.Query(transaction, $"""
        SELECT tool.request_id, tool.call_id, b.background_number, tool.arguments_json, child.session_id,
            r.run_id, r.outcome, r.error
        FROM execution_runs parent {ChildEdges}
        LEFT JOIN execution_background_calls b ON b.request_id = tool.request_id AND b.call_id = tool.call_id
        WHERE parent.run_id = $run AND parent.session_id = $session AND parent.history_revision = $revision
          AND (r.outcome IS NOT NULL OR r.stopping = 0)
        ORDER BY tool.request_id, tool.call_index;
        """, row => new RecoveredDelegation(row.Guid("request_id"), row.String("call_id"), row.NullableLong("background_number"),
          row.String("arguments_json"), row.Guid("session_id"), row.Guid("run_id"),
          row.NullableInt("outcome") is { } outcome
            ? new SessionExecutionResult(row.Guid("run_id"), (ExecutionOutcome)outcome, row.NullableString("error")) : null),
        ExecutionSql.Parameters(identity)));

  private Guid FindPrimary(SqliteTransaction transaction, Guid sessionId) => database.QuerySingleOrDefault(transaction, """
      WITH RECURSIVE ancestors(id, parent) AS (
          SELECT session_id, parent_session_id FROM sessions WHERE session_id = $session
          UNION ALL SELECT s.session_id, s.parent_session_id FROM sessions s JOIN ancestors a ON a.parent = s.session_id
      ) SELECT id FROM ancestors WHERE parent IS NULL;
      """, row => row.Guid("id"), ("$session", sessionId));

  internal sealed record PauseWait(Guid Id, Guid PrimaryId) {
    internal TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
  }
}

internal readonly record struct InterruptControl(Guid Id, Guid? PendingResumeOperationId);

internal sealed record RecoveredExecution(Guid Id, LlmSelection Selection, ManualCompactionRequest? Compaction);

internal sealed record RecoveredDelegation(Guid RequestId, string CallId, long? BackgroundNumber, string Arguments,
    Guid ChildId, Guid ExecutionId, SessionExecutionResult? Settlement) {
  internal bool Background => BackgroundNumber.HasValue;
}
