using Microsoft.Data.Sqlite;
using Urd.Core.Context;
using Urd.Core.Execution;
using Urd.Core.Providers;
using Urd.Core.Sessions;

namespace Urd.Core.Storage;

// Creates execution requests and retains stop and settlement facts. The caller joins request cleanup first.
internal sealed class SessionExecutionStorage(Database database, ToolResultCodec toolResults,
    AuxiliaryConversationStorage auxiliaryConversations, UserMessageStorage userMessages, LlmResponseStorage responses,
    UserImageStorage userImages, Action<Guid> historyRetracted) {
  private readonly LlmContextReader contextReader = new(database, toolResults, userImages);

  // A first-presented agent question is written into the request it is claimed by. A waking
  // question may create the request on its own; otherwise it rides along with other ready work.
  internal ClaimedLlmRequest? CreateRequest(ExecutionIdentity execution, Guid requestId, QuestionPresentation? question) =>
      database.Write(transaction => CreateRequest(transaction, execution, requestId, question));

  // Starts an idle session's run for its broker head: the question is admitted like new input
  // with agent provenance, and the run's first request claims it in the same transaction, so the
  // driver never owns a run without a claim. Any refusal rolls the whole start back.
  internal ClaimedLlmRequest StartQuestionRun(ExecutionIdentity run, Guid requestId, QuestionPresentation question,
      LlmSelection selection) => database.Write(transaction => {
    var submission = new UserMessageSubmission(question.QuestionId, run.HistoryRevision, question.Prompt, selection);
    (UserMessageReceipt receipt, bool accepted, _) = userMessages.Submit(transaction, run.SessionId, run.HistoryRevision,
        submission, accepting: true, run.ExecutionId, provenance: InputProvenance.AgentQuestion,
        senderSessionId: question.SenderId);
    if (!accepted || receipt.ExecutionId != run.ExecutionId)
      throw new InvalidOperationException("The recipient agent refused new work.");
    return CreateRequest(transaction, run, requestId, question: null)
        ?? throw new InvalidOperationException("The recipient agent's run could not claim its question.");
  });

  // An idle wake uses the most recent saved run selection, not a new model choice.
  internal LlmSelection? ReadLatestSelection(Guid sessionId) => database.Read(transaction =>
    LlmSelectionJson.Read(database.Scalar<string?>(transaction, """
      SELECT COALESCE(r.llm_selection_json, d.llm_selection_json) FROM execution_runs r
      LEFT JOIN input_decisions d ON d.session_id = r.session_id AND d.input_id = r.input_id
      WHERE r.session_id = $session AND r.queued_after_compaction IS NULL
          AND COALESCE(r.llm_selection_json, d.llm_selection_json) IS NOT NULL
      ORDER BY r.ordinal DESC LIMIT 1;
      """, ("$session", sessionId))));

  private ClaimedLlmRequest? CreateRequest(SqliteTransaction transaction, ExecutionIdentity execution, Guid requestId,
      QuestionPresentation? question) {
    int insertedRequestCount = database.Execute(transaction, $"""
      INSERT INTO execution_requests (request_id, run_id, request_index, attempt)
      SELECT $request, r.run_id,
          COALESCE((SELECT MAX(request_index) + 1 FROM execution_requests WHERE run_id = r.run_id), 0), 1
      FROM execution_runs r JOIN sessions s ON s.session_id = r.session_id
      WHERE r.session_id = $session AND r.run_id = $run
          AND {ExecutionSql.CurrentRunCondition}
          AND NOT EXISTS (SELECT 1 FROM execution_requests q
              WHERE q.run_id = r.run_id AND (q.outcome IS NULL OR q.outcome <> {(int)ExecutionOutcome.Completed}))
          AND NOT EXISTS (SELECT 1 FROM execution_tools t WHERE t.run_id = r.run_id
              AND (t.background = 0 OR t.started = 0) AND (t.outcome IS NULL OR t.result_json IS NULL))
          AND ($presents = 1 OR EXISTS (SELECT 1 FROM execution_tool_completions c
                  WHERE c.session_id = $session AND c.history_revision = $revision AND c.claimed_request_id IS NULL)
              OR EXISTS (SELECT 1 FROM execution_inputs i WHERE i.run_id = r.run_id
                  AND i.request_id IS NULL AND i.outcome IS NULL)
              OR EXISTS (SELECT 1 FROM execution_tools t JOIN execution_requests q ON q.request_id = t.request_id
                  WHERE q.run_id = r.run_id AND q.request_index =
                      (SELECT MAX(request_index) FROM execution_requests WHERE run_id = r.run_id))
              OR (r.kind = $continuation AND NOT EXISTS (
                  SELECT 1 FROM execution_requests first_request WHERE first_request.run_id = r.run_id)));
      """,
        ExecutionSql.Parameters(execution, ("$request", requestId), ("$continuation", (int)ExecutionRunKind.Continuation),
          ("$presents", question is { Wakes: true } ? 1 : 0)));
    if (insertedRequestCount == 0)
      return null;

    PublishCompletions(transaction, execution.SessionId, execution.HistoryRevision, requestId);
    database.Execute(transaction, """
      UPDATE execution_tool_completions SET claimed_request_id = $request
      WHERE session_id = $session AND history_revision = $revision AND claimed_request_id IS NULL;
      UPDATE execution_inputs SET request_id = $request
      WHERE run_id = $run AND request_id IS NULL AND outcome IS NULL;
      """, ExecutionSql.Parameters(execution, ("$request", requestId)));
    if (question is { First: true })
      userMessages.InsertPresentedQuestion(transaction, execution, requestId, question);
    return CaptureRequest(transaction, execution, requestId);
  }

  internal ClaimedLlmRequest? CaptureInterruptedRequest(ExecutionIdentity execution) => database.Read(transaction =>
      ReadOpenRequest(transaction, execution.ExecutionId) is { } id ? CaptureRequest(transaction, execution, id) : null);

  // Rebuild only an unanswered exchange. Never move steering inputs, replay a tool or
  // publish a completion behind a partial response. The old stream must already be closed.
  internal ClaimedLlmRequest? RefreshUnansweredRequest(ExecutionIdentity execution, Guid requestId) =>
      database.Write(transaction => {
        int claimed = database.Execute(transaction, $"""
          UPDATE execution_tool_completions SET claimed_request_id = $request
          WHERE session_id = $session AND history_revision = $revision AND claimed_request_id IS NULL
              AND EXISTS (SELECT 1 FROM execution_requests q JOIN execution_runs r ON r.run_id = q.run_id
                  JOIN sessions s ON s.session_id = r.session_id
                  WHERE r.session_id = $session AND q.run_id = $run AND q.request_id = $request
                      AND {ExecutionSql.CurrentRunCondition} AND q.outcome IS NULL AND q.response_final = 0
                      AND q.next_chunk_index = 0 AND q.usage_json IS NULL AND q.response_id IS NULL
                      AND NOT EXISTS (SELECT 1 FROM execution_messages m WHERE m.request_id = q.request_id
                          AND m.role IN ({(int)TranscriptEntryKind.Text}, {(int)TranscriptEntryKind.Tool}))
                      AND NOT EXISTS (SELECT 1 FROM execution_tools t WHERE t.request_id = q.request_id));
          """, ExecutionSql.Parameters(execution, ("$request", requestId)));
        if (claimed == 0)
          return null;
        PublishCompletions(transaction, execution.SessionId, execution.HistoryRevision, requestId);
        return CaptureRequest(transaction, execution, requestId);
      });

  private ClaimedLlmRequest CaptureRequest(SqliteTransaction transaction, ExecutionIdentity execution, Guid requestId) {
    var (compactionId, prepare) = contextReader.Capture(transaction,
        execution.SessionId, execution.HistoryRevision, execution.ExecutionId, requestId);
    return new(requestId, ReadClaimStamp(transaction, execution, compactionId), prepare);
  }

  private Guid? ReadOpenRequest(SqliteTransaction transaction, Guid runId) => database.QuerySingleOrDefault<Guid?>(transaction,
      "SELECT request_id FROM execution_requests WHERE run_id = $run AND outcome IS NULL ORDER BY request_index DESC LIMIT 1;",
      row => row.Guid("request_id"), ("$run", runId));

  // The context stamp claimed at request creation: the latest compaction boundary and every
  // continuation omission applying to this run's tail. Requests send it to their tool calls so
  // consumers can tell when a captured baseline has left what the model can still recall.
  private ContextStamp ReadClaimStamp(SqliteTransaction transaction, ExecutionIdentity execution, Guid? compactionId) =>
      new(execution.HistoryRevision, compactionId,
          database.Scalar<int>(transaction, """
            SELECT COUNT(*) FROM execution_runs omitted
            WHERE omitted.session_id = $session AND omitted.history_revision = $revision
                AND omitted.kind = $continuation
                AND omitted.continuation_omitted_request_id IS NOT NULL
                AND omitted.ordinal <= (SELECT r.ordinal FROM execution_runs r WHERE r.run_id = $run);
            """, ExecutionSql.Parameters(execution, ("$continuation", (int)ExecutionRunKind.Continuation))));

  internal bool RemovePendingInput(ExecutionIdentity execution, Guid deliveryId, Guid submissionId) => database.Write(transaction =>
    database.Execute(transaction, $"""
      UPDATE execution_inputs SET outcome = $cancelled, not_sent = 0
      WHERE session_id = $session AND run_id = $delivery AND input_id = $input AND request_id IS NULL AND outcome IS NULL
          AND EXISTS (SELECT 1 FROM execution_runs r JOIN sessions s ON s.session_id = r.session_id
              JOIN execution_runs delivery ON delivery.run_id = execution_inputs.run_id
              WHERE r.session_id = $session AND r.run_id = $run AND {ExecutionSql.CurrentRunCondition}
                  AND (delivery.run_id = r.run_id OR delivery.queued_after_compaction = r.run_id)
                  AND (delivery.input_id IS NULL OR delivery.input_id <> $input));
      """, ExecutionSql.Parameters(execution, ("$delivery", deliveryId), ("$input", submissionId),
        ("$cancelled", (int)ExecutionOutcome.Cancelled))) == 1);

  // A rejected provider request may be retried only before any output or call was observed.
  internal bool CanRetryOverflow(Guid sessionId, Guid runId, Guid requestId) => database.Read(transaction =>
    database.Scalar<bool>(transaction, $"""
      SELECT EXISTS (SELECT 1 FROM execution_requests q JOIN execution_runs r ON r.run_id = q.run_id
          WHERE q.request_id = $request AND q.run_id = $run AND r.session_id = $session
              AND q.outcome IS NULL AND q.next_chunk_index = 0 AND r.stopping = 0 AND r.outcome IS NULL
              AND NOT EXISTS (SELECT 1 FROM execution_messages m WHERE m.request_id = q.request_id
                  AND m.role IN ({(int)TranscriptEntryKind.Text}, {(int)TranscriptEntryKind.Tool}))
              AND NOT EXISTS (SELECT 1 FROM execution_tools t WHERE t.request_id = q.request_id));
      """, ("$session", sessionId), ("$run", runId), ("$request", requestId)));

  // The marker and its user entries share a transaction. A repeat hook never allocates
  // entries again, and the stopped/settled/revision checks also apply to repeats.
  internal bool StartRequest(ExecutionIdentity execution, Guid requestId, StartingContext? startingContext = null) {
    return database.Write(transaction => {
      int startedRequestCount = database.Execute(transaction, $"""
        UPDATE execution_requests SET attempt = 2,
            compaction_id = (SELECT compaction_id FROM session_compactions
                WHERE session_id = $session AND history_revision = $revision ORDER BY ordinal DESC LIMIT 1)
        WHERE request_id = $request AND run_id = $run AND outcome IS NULL AND attempt IN (1, 2)
            AND EXISTS (SELECT 1 FROM execution_runs r JOIN sessions s ON s.session_id = r.session_id
                WHERE r.run_id = $run AND r.session_id = $session AND {ExecutionSql.CurrentRunCondition}
                    AND ($boundary IS NULL OR $boundary = COALESCE((SELECT c.compaction_id
                        FROM session_compactions c WHERE c.session_id = $session AND c.history_revision = $revision
                        ORDER BY c.ordinal DESC LIMIT 1), '00000000-0000-0000-0000-000000000000')));
        """, ExecutionSql.Parameters(execution, ("$request", requestId),
          ("$boundary", startingContext?.BoundaryId)));
      if (startedRequestCount == 0)
        return false;

      if (startingContext is not null)
        new StartingContextStorage(database).Activate(transaction, execution.SessionId, startingContext);

      database.Execute(transaction, $"""
        INSERT INTO execution_messages (
            session_id, history_revision, run_id, role, message_id, input_id, request_id, created_at, layout_weight)
        SELECT i.session_id, $revision, i.run_id, {(int)TranscriptEntryKind.User}, i.input_id, i.input_id, $request, $created,
            256 + length(d.original_text_utf8)
        FROM execution_inputs i JOIN input_decisions d ON d.session_id = i.session_id AND d.input_id = i.input_id
        WHERE i.run_id = $run AND i.request_id = $request
            AND NOT EXISTS (SELECT 1 FROM execution_messages m
                WHERE m.run_id = i.run_id AND m.role = {(int)TranscriptEntryKind.User} AND m.message_id = i.input_id)
        ORDER BY i.ordinal;
        """, ExecutionSql.Parameters(execution, ("$request", requestId), ("$created", StorageText.UtcTimestamp())));
      return true;
    });
  }

  internal StopReceipt RequestStop(Guid sessionId, Guid executionId, bool ownsExecution, bool allowUnownedCancellation = true,
      bool verifyCheckpoint = false, Guid? expectedInterruptId = null) {
    return database.Write(transaction => {
      StopReceipt? receipt = database.QuerySingleOrDefault(transaction,
          "SELECT outcome FROM execution_runs WHERE session_id = $session AND run_id = $run;",
          row => row.NullableInt("outcome") is { } outcome
              ? new StopReceipt(executionId, StopStatus.Settled, (ExecutionOutcome)outcome)
              : new StopReceipt(executionId, StopStatus.Requested),
          ("$session", sessionId), ("$run", executionId));
      if (receipt is null)
        return new StopReceipt(executionId, StopStatus.NotFound);

      if (receipt.Status == StopStatus.Settled)
        return receipt;

      if (!ownsExecution) {
        if (!allowUnownedCancellation)
          return new(executionId, StopStatus.Stale);
        // Only a primary's durable pause proves this unowned run is a resumable checkpoint.
        ExecutionIdentity[] tree = ReadOwnedTree(transaction, sessionId, executionId, requirePause: true);
        if (tree.Length == 0)
          return new StopReceipt(executionId, StopStatus.Unavailable);
        Guid? interruptId = database.QuerySingleOrDefault<Guid?>(transaction, """
          SELECT pause_id FROM execution_pauses WHERE primary_session_id = $session AND run_id = $run AND reason = $reason;
          """, row => row.Guid("pause_id"), ("$session", sessionId), ("$run", executionId), ("$reason", (int)PauseReason.Interrupted));
        if (verifyCheckpoint && expectedInterruptId != interruptId)
          return new StopReceipt(executionId, StopStatus.Stale);
        CancelSavedTree(transaction, tree, checkpointed: true);
        // End settles the run, not the explicit interruption of queue dispatch.
        if (interruptId is not null)
          userMessages.Operations.HoldQueue(transaction, sessionId);
        return receipt;
      }

      PromptQueueStorage.RequeueUnclaimed(database, transaction, executionId);
      database.Execute(transaction, $"""
        UPDATE execution_runs SET stopping = 1
        WHERE session_id = $session AND run_id = $run AND stopping = 0 AND outcome IS NULL;
        UPDATE execution_inputs SET outcome = {(int)ExecutionOutcome.Cancelled},
            not_sent = CASE WHEN provenance <> $agentQuestion AND NOT EXISTS (SELECT 1 FROM execution_messages m
                WHERE m.run_id = execution_inputs.run_id AND m.role = {(int)TranscriptEntryKind.User}
                    AND m.input_id = execution_inputs.input_id) THEN 1 ELSE 0 END
        WHERE session_id = $session AND request_id IS NULL AND outcome IS NULL
            AND (run_id = $run OR run_id = (SELECT run_id FROM execution_runs
                WHERE queued_after_compaction = $run AND outcome IS NULL))
            AND EXISTS (SELECT 1 FROM execution_runs WHERE run_id = $run AND stopping = 1 AND outcome IS NULL);
        """, ("$session", sessionId), ("$run", executionId), ("$agentQuestion", (int)InputProvenance.AgentQuestion));
      return receipt;
    });
  }

  // The caller has joined all owned work, including cancellation callbacks, before settlement.
  internal SessionExecutionResult? TryFinish(Guid sessionId, Guid executionId, ExecutionOutcome driverOutcome) =>
      TryFinish(sessionId, executionId, driverOutcome, canStartQueuedInput: false).Result;

  internal (SessionExecutionResult? Result, QueuedInputStart? Next) TryFinish(Guid sessionId, Guid executionId,
      ExecutionOutcome driverOutcome, bool canStartQueuedInput, WorkingTimeCheckpoint? checkpoint = null) {
    if (!Enum.IsDefined(driverOutcome))
      throw new ArgumentOutOfRangeException(nameof(driverOutcome));

    return database.Write(transaction => Finish(transaction, sessionId, executionId, driverOutcome, canStartQueuedInput,
        checkpoint: checkpoint));
  }

  private (SessionExecutionResult?, QueuedInputStart?) Finish(SqliteTransaction transaction, Guid sessionId, Guid executionId,
      ExecutionOutcome driverOutcome, bool canStartQueuedInput, bool cancelSavedChildren = true, bool checkpointed = false,
      WorkingTimeCheckpoint? checkpoint = null) {
    RunFinishState? state = database.QuerySingleOrDefault(transaction, $"""
      SELECT r.outcome, r.stopping,
          (SELECT q.outcome FROM execution_requests q WHERE q.run_id = r.run_id
              ORDER BY q.request_index DESC LIMIT 1) AS last_outcome,
          (EXISTS (SELECT 1 FROM execution_inputs i WHERE i.run_id = r.run_id AND i.request_id IS NULL AND i.outcome IS NULL)
              OR EXISTS (SELECT 1 FROM execution_tool_completions c WHERE c.session_id = r.session_id
                  AND c.history_revision = r.history_revision AND c.claimed_request_id IS NULL)) AS pending_inputs,
          EXISTS (SELECT 1 FROM execution_tools t WHERE t.run_id = r.run_id
              AND (t.outcome IS NULL OR t.result_json IS NULL)) AS missing_results,
          EXISTS (SELECT 1 FROM auxiliary_conversations c WHERE c.run_id = r.run_id AND (
              EXISTS (SELECT 1 FROM auxiliary_requests q
                  WHERE q.conversation_id = c.conversation_id AND q.outcome IS NULL)
              OR EXISTS (SELECT 1 FROM auxiliary_tools t
                  WHERE t.conversation_id = c.conversation_id AND t.result_json IS NULL))) AS auxiliary_work_pending,
          EXISTS (SELECT 1 FROM execution_tools t JOIN execution_requests q ON q.request_id = t.request_id
              WHERE q.run_id = r.run_id AND q.request_index =
                  (SELECT MAX(request_index) FROM execution_requests WHERE run_id = r.run_id)) AS needs_tool_continuation,
          r.kind = $compaction AS is_compaction,
          COALESCE((SELECT substr(q.error, 1, 1024) FROM execution_requests q
              WHERE q.run_id = r.run_id AND q.outcome = {(int)ExecutionOutcome.Failed}
              ORDER BY q.request_index DESC LIMIT 1), substr(r.error, 1, 1024)) AS error,
          r.working_started_at
      FROM execution_runs r WHERE r.session_id = $session AND r.run_id = $run AND r.queued_after_compaction IS NULL;
      """, row => new RunFinishState((ExecutionOutcome?)row.NullableInt("outcome"), row.Bool("stopping"),
        (ExecutionOutcome?)row.NullableInt("last_outcome"), row.Bool("pending_inputs"), row.Bool("missing_results"),
        row.Bool("needs_tool_continuation"), row.Bool("auxiliary_work_pending"), row.Bool("is_compaction"),
        row.NullableString("error"), row.NullableTimestamp("working_started_at")),
      ("$session", sessionId), ("$run", executionId), ("$compaction", (int)ExecutionRunKind.Compaction));
    if (ChooseFinalOutcome(state, driverOutcome) is not { } settlement)
      return default;

    var result = new SessionExecutionResult(executionId, settlement.Outcome, settlement.Error);
    if (settlement.AlreadySettled)
      return (result, null);

    if (checkpointed || settlement.Outcome == ExecutionOutcome.Failed)
      PromptQueueStorage.RequeueUnclaimed(database, transaction, executionId, includeInitiator: checkpointed);

    // Cleanup joined the live tree. A cold resume may have been stopped before all saved
    // children acquired drivers. Retire what is still owned before settling the parent call.
    if (cancelSavedChildren && settlement.Outcome != ExecutionOutcome.Completed)
      CancelSavedTree(transaction, ReadOwnedTree(transaction, sessionId, executionId).Skip(1));

    auxiliaryConversations.Retire(transaction, executionId, settlement.Outcome);
    TimeSpan elapsed = settlement.StartedAt is { } startedAt
        ? DateTimeOffset.UtcNow - startedAt : TimeSpan.Zero;
    // A paused run's closed interval was already accounted for, including any known gaps.
    bool unknownDuration = (!checkpointed && settlement.StartedAt is null) || (checkpoint is null && elapsed < TimeSpan.Zero);
    long elapsedMilliseconds = elapsed > TimeSpan.Zero ? (long)elapsed.TotalMilliseconds : 0L;
    if (checkpoint is not null && settlement.StartedAt is not null) {
      WorkingTimeBuckets.Add(database, transaction, sessionId, checkpoint);
      elapsedMilliseconds = checkpoint.Milliseconds;
    }
    int updatedSessionCount = database.Execute(transaction, """
      UPDATE sessions SET completed_working_ms = completed_working_ms + $elapsed,
          working_time_incomplete = CASE WHEN $unknown = 1 THEN 1 ELSE working_time_incomplete END
      WHERE session_id = $session AND EXISTS (SELECT 1 FROM execution_runs
          WHERE session_id = $session AND run_id = $run AND outcome IS NULL);
      """, ("$session", sessionId), ("$run", executionId), ("$elapsed", elapsedMilliseconds),
        ("$unknown", unknownDuration ? 1 : 0));
    if (updatedSessionCount != 1)
      throw new InvalidOperationException("The active execution working-time interval could not be settled.");

    database.Execute(transaction, $"""
      UPDATE execution_tool_completions SET claimed_request_id = NULL WHERE claimed_request_id IN (
          SELECT request_id FROM execution_requests WHERE run_id = $run AND attempt = 1);
      UPDATE execution_messages SET end_chunk_index = (
          SELECT next_chunk_index FROM execution_requests q WHERE q.request_id = execution_messages.request_id)
      WHERE run_id = $run AND role = {(int)TranscriptEntryKind.Text} AND end_chunk_index IS NULL;
      UPDATE execution_requests SET outcome = $outcome WHERE run_id = $run AND outcome IS NULL;
      UPDATE execution_inputs SET outcome = $outcome,
          not_sent = CASE WHEN provenance <> $agentQuestion AND (request_id IS NULL OR EXISTS (
              SELECT 1 FROM execution_requests q WHERE q.request_id = execution_inputs.request_id AND q.attempt = 1))
              AND NOT EXISTS (SELECT 1 FROM execution_messages m WHERE m.run_id = execution_inputs.run_id
                  AND m.role = {(int)TranscriptEntryKind.User} AND m.input_id = execution_inputs.input_id) THEN 1 ELSE 0 END
      WHERE run_id = $run AND outcome IS NULL;
      UPDATE execution_tools SET outcome = $toolOutcome, interrupted = 1,
          error = CASE WHEN started = 0 THEN 'Tool was not executed.' ELSE 'Tool result unavailable; effects may have occurred.' END,
          result_json = CASE WHEN started = 0 THEN $unstartedResult ELSE $unknownResult END,
          ended_at = CASE WHEN started = 1 THEN $ended ELSE NULL END
      WHERE run_id = $run AND result_json IS NULL;
      DELETE FROM execution_pauses WHERE run_id = $run;
      -- Adding measured work does not make an incomplete run's total known.
      UPDATE execution_runs SET outcome = $outcome, working_started_at = NULL,
          working_ms = CASE WHEN $unknown THEN NULL ELSE working_ms + $elapsed END
      WHERE session_id = $session AND run_id = $run;
      """,
        ("$session", sessionId), ("$run", executionId), ("$outcome", (int)settlement.Outcome),
        ("$elapsed", elapsedMilliseconds), ("$unknown", unknownDuration),
        ("$agentQuestion", (int)InputProvenance.AgentQuestion),
        ("$ended", StorageText.UtcTimestamp()),
        ("$unstartedResult", toolResults.Error("Tool was not executed.")),
        ("$unknownResult", toolResults.Error("Tool result unavailable; effects may have occurred.")),
        ("$toolOutcome", (int)(settlement.Outcome == ExecutionOutcome.Cancelled
            ? ExecutionOutcome.Cancelled : ExecutionOutcome.Failed)));
    QueueMissingCompletions(transaction, executionId);
    long revision = database.Scalar<long>(transaction,
        "SELECT history_revision FROM execution_runs WHERE run_id = $run;", ("$run", executionId));
    PublishCompletions(transaction, sessionId, revision);
    if (settlement.Outcome == ExecutionOutcome.Completed && !state!.IsCompaction)
      TranscriptFoldStorage.RecordSettlement(database, transaction, sessionId, executionId);
    QueuedInputStart? next = state!.IsCompaction
        ? SettleCompactionQueue(transaction, executionId, settlement.Outcome, canStartQueuedInput) : null;
    return (result, next);
  }

  private ExecutionIdentity[] ReadOwnedTree(SqliteTransaction transaction, Guid sessionId, Guid runId,
      bool requirePause = false, bool excludeStopping = false) => database.Query(transaction, $"""
      WITH RECURSIVE tree(run_id, session_id, history_revision, depth) AS (
          SELECT r.run_id, r.session_id, r.history_revision, 0 FROM execution_runs r
          WHERE r.session_id = $session AND r.run_id = $run AND r.outcome IS NULL AND r.queued_after_compaction IS NULL
              AND ($excludeStopping = 0 OR r.stopping = 0)
              AND ($requirePause = 0 OR EXISTS (SELECT 1 FROM execution_pauses p WHERE p.primary_session_id = $session))
          UNION ALL
          SELECT r.run_id, r.session_id, r.history_revision, parent.depth + 1
          FROM tree parent {ExecutionPauseStorage.ChildEdges}
          WHERE r.outcome IS NULL AND ($excludeStopping = 0 OR r.stopping = 0)
      ) SELECT run_id, session_id, history_revision FROM tree ORDER BY depth;
      """, ReadIdentity, ("$session", sessionId), ("$run", runId), ("$requirePause", requirePause),
        ("$excludeStopping", excludeStopping)).ToArray();

  // Called with the live tree guarded. Replace any provider pauses with the full tree's
  // interrupt intent, which survives a crash before callbacks drain.
  internal HashSet<Guid> RequestInterrupt(ExecutionIdentity primary, Guid? interruptId = null,
      SessionOperation? operation = null) => database.Write(transaction => {
    ExecutionIdentity[] tree = ReadOwnedTree(transaction, primary.SessionId, primary.ExecutionId, excludeStopping: true);
    if (tree.Length == 0 || tree[0] != primary)
      throw new InvalidOperationException("The execution no longer owns the tree to interrupt.");
    database.Execute(transaction, "DELETE FROM execution_pauses WHERE primary_session_id = $primary;",
        ("$primary", primary.SessionId));
    foreach (ExecutionIdentity run in tree)
      database.Execute(transaction, """
        INSERT INTO execution_pauses (pause_id, primary_session_id, run_id, reason, purpose)
        VALUES ($pause, $primary, $run, $reason, 'execution');
        """, ("$pause", run == primary ? interruptId ?? Guid.NewGuid() : Guid.NewGuid()),
        ("$primary", primary.SessionId), ("$run", run.ExecutionId),
        ("$reason", (int)PauseReason.Interrupted));
    userMessages.Operations.ClearQueueControl(transaction, primary.SessionId);
    if (operation is { } addressed)
      userMessages.Operations.SaveInterrupt(transaction, primary.SessionId, addressed, OperationInterruptStatus.Requested,
          primary.ExecutionId, interruptId);
    return tree.Select(run => run.ExecutionId).ToHashSet();
  });

  internal (bool RemovedEntries, bool HasPendingResume) FinishInterrupt(ExecutionIdentity run, WorkingTimeCheckpoint? checkpoint = null) {
    var (removed, pendingResume) = database.Write(transaction => {
      bool pending = database.QuerySingleOrDefault<bool?>(transaction, """
        SELECT resume_operation_id IS NOT NULL AS pending_resume FROM execution_pauses
        WHERE run_id = $run AND reason = $reason;
        """, row => row.Bool("pending_resume"), ("$run", run.ExecutionId), ("$reason", (int)PauseReason.Interrupted))
          ?? throw new InvalidOperationException("The execution's interrupt checkpoint was revoked.");
      return (CheckpointPausedExecution(transaction, run, interrupted: true, restarting: false, checkpoint), pending);
    });
    if (removed)
      historyRetracted(run.SessionId);
    return (removed, pendingResume);
  }

  // Revoke the checkpoint without settling anything: cleanup may still be running or have
  // failed. Startup will use ordinary unfinished-work recovery, not the paused ownership path.
  internal ExecutionIdentity? FenceFaultedInterrupt(ExecutionIdentity failed) => database.Write<ExecutionIdentity?>(transaction => {
    ExecutionIdentity? primary = database.QuerySingleOrDefault<ExecutionIdentity?>(transaction, """
      WITH RECURSIVE ancestors(session_id, parent_session_id) AS (
          SELECT s.session_id, s.parent_session_id FROM sessions s JOIN execution_runs r ON r.session_id = s.session_id
          WHERE s.session_id = $session AND r.run_id = $run AND r.history_revision = $revision AND r.outcome IS NULL
          UNION ALL
          SELECT s.session_id, s.parent_session_id FROM sessions s JOIN ancestors a ON a.parent_session_id = s.session_id
      )
      SELECT r.run_id, r.session_id, r.history_revision FROM ancestors a JOIN execution_runs r ON r.session_id = a.session_id
      WHERE a.parent_session_id IS NULL AND r.outcome IS NULL AND r.queued_after_compaction IS NULL;
      """, row => ReadIdentity(row), ExecutionSql.Parameters(failed));
    if (primary is not { } root)
      return null;

    foreach (ExecutionIdentity owned in ReadOwnedTree(transaction, root.SessionId, root.ExecutionId))
      database.Execute(transaction, """
        UPDATE execution_runs SET stopping = 1, error = COALESCE(error, 'Interrupt drain failed.') WHERE run_id = $run;
        """, ("$run", owned.ExecutionId));
    database.Execute(transaction, "DELETE FROM execution_pauses WHERE primary_session_id = $primary;", ("$primary", root.SessionId));
    return root;
  });

  // The rejoin has released its handle without starting a driver. The parent guard excludes
  // interruption while we verify the original pending call and settle just its saved branch.
  internal void CancelSavedDelegation(ExecutionIdentity owner, RecoveredDelegation call) {
    database.Write(transaction => {
      bool owned = database.Scalar<bool>(transaction, $"""
        SELECT EXISTS (
          SELECT 1 FROM execution_runs parent JOIN sessions s ON s.session_id = parent.session_id
          {ExecutionPauseStorage.ChildEdges}
          WHERE parent.session_id = $session AND parent.run_id = $run
              AND parent.history_revision = $revision AND s.history_revision = $revision
              AND parent.outcome IS NULL AND parent.stopping = 0
              AND tool.request_id = $request AND tool.call_id = $call
              AND child.session_id = $child AND r.run_id = $childRun AND child.history_revision = r.history_revision
              AND r.outcome IS NULL AND r.stopping = 0);
        """, ExecutionSql.Parameters(owner, ("$request", call.RequestId), ("$call", call.CallId),
            ("$child", call.ChildId), ("$childRun", call.ExecutionId)));
      if (!owned)
        throw new InvalidOperationException("The execution no longer owns the saved delegation.");
      CancelSavedTree(transaction, ReadOwnedTree(transaction, call.ChildId, call.ExecutionId));
      return true;
    });
  }

  private void CancelSavedTree(SqliteTransaction transaction, IEnumerable<ExecutionIdentity> tree, bool checkpointed = false) {
    foreach (ExecutionIdentity run in tree.Reverse()) {
      var (saved, _) = Finish(transaction, run.SessionId, run.ExecutionId, ExecutionOutcome.Cancelled,
          canStartQueuedInput: false, cancelSavedChildren: false, checkpointed: checkpointed);
      if (saved is not { Outcome: ExecutionOutcome.Cancelled })
        throw new InvalidOperationException("The saved execution could not be cancelled.");
    }
  }

  // Compaction and the handoff commit together: there is never an idle gap that can admit other work.
  private QueuedInputStart? SettleCompactionQueue(SqliteTransaction transaction, Guid compactionId,
      ExecutionOutcome outcome, bool canStart) {
    QueuedInputStart? queued = database.QuerySingleOrDefault(transaction, """
      SELECT run_id, llm_selection_json FROM execution_runs WHERE queued_after_compaction = $compaction AND outcome IS NULL;
      """, row => new QueuedInputStart(row.Guid("run_id"), LlmSelectionJson.Read(row.String("llm_selection_json"))!),
      ("$compaction", compactionId));
    if (queued is null)
      return null;

    if (outcome != ExecutionOutcome.Cancelled && canStart && database.Execute(transaction, """
        UPDATE execution_runs SET queued_after_compaction = NULL, working_started_at = $started
        WHERE run_id = $run AND history_revision = (
            SELECT s.history_revision FROM sessions s WHERE s.session_id = execution_runs.session_id);
        """, ("$run", queued.ExecutionId), ("$started", StorageText.UtcTimestamp())) == 1)
      return queued;

    database.Execute(transaction, """
      UPDATE execution_inputs SET outcome = $cancelled, not_sent = 1 WHERE run_id = $run AND outcome IS NULL;
      UPDATE execution_runs SET queued_after_compaction = NULL, outcome = $cancelled WHERE run_id = $run;
      """, ("$run", queued.ExecutionId), ("$cancelled", (int)ExecutionOutcome.Cancelled));
    return null;
  }

  // Host-only startup operation, under its exclusive data-directory lease. Opening a store
  // alone never changes history or restarts work. Completed facts remain untouched.
  internal void RecoverInterruptedExecutions() {
    database.Write(transaction => {
      ExecutionPauseStorage.RevokePendingResumes(database, transaction);
      var preserved = database.Query(transaction, $"""
          {ExecutionPauseStorage.PausedTree}
          SELECT r.run_id, r.session_id, r.history_revision, EXISTS (SELECT 1 FROM execution_pauses p
              WHERE p.run_id = r.run_id AND p.reason = $reason) AS interrupted
          FROM execution_runs r JOIN tree ON r.run_id = tree.run_id;
          """, row => (Run: ReadIdentity(row), Interrupted: row.Bool("interrupted")), ("$reason", (int)PauseReason.Interrupted));
      var preservedIds = preserved.Select(entry => entry.Run.ExecutionId).ToHashSet();
      foreach (var (run, pausedByInterrupt) in preserved)
        CheckpointPausedExecution(transaction, run, pausedByInterrupt, restarting: true);

      var interrupted = database.Query(transaction, """
          SELECT run_id, session_id, history_revision, queued_after_compaction FROM execution_runs WHERE outcome IS NULL;
          """, row => (Run: ReadIdentity(row), QueuedAfter: row.NullableGuid("queued_after_compaction")));
      foreach (var (run, queuedAfter) in interrupted) {
        if (preservedIds.Contains(queuedAfter ?? run.ExecutionId))
          continue;
        PromptQueueStorage.RequeueUnclaimed(database, transaction, run.ExecutionId);
        database.Execute(transaction, $"""
          UPDATE execution_tool_completions SET claimed_request_id = NULL WHERE claimed_request_id IN (
              SELECT request_id FROM execution_requests WHERE run_id = $run AND attempt = 1);
          UPDATE execution_messages SET end_chunk_index = (
              SELECT next_chunk_index FROM execution_requests q WHERE q.request_id = execution_messages.request_id)
          WHERE run_id = $run AND role = {(int)TranscriptEntryKind.Text} AND end_chunk_index IS NULL;
          UPDATE execution_inputs SET outcome = $failed,
              not_sent = CASE WHEN provenance <> $agentQuestion AND (request_id IS NULL OR EXISTS (SELECT 1 FROM execution_requests q
                  WHERE q.request_id = execution_inputs.request_id AND q.attempt = 1)) THEN 1 ELSE 0 END
          WHERE run_id = $run AND outcome IS NULL;
          UPDATE execution_requests SET outcome = $failed, error = 'Interrupted by backend shutdown.'
          WHERE run_id = $run AND outcome IS NULL;
          UPDATE execution_tools SET outcome = $failed, interrupted = 1,
              error = CASE WHEN started = 0 THEN $unstarted WHEN name = $ask THEN $askInterrupted ELSE $unknown END,
              result_json = CASE WHEN started = 0 THEN $unstartedResult
                  WHEN name = $ask THEN $askInterruptedResult ELSE $unknownResult END,
              ended_at = CASE WHEN started = 1 THEN $ended ELSE NULL END
          WHERE run_id = $run AND result_json IS NULL;
          UPDATE sessions SET working_time_incomplete = 1 WHERE session_id = $session;
          DELETE FROM execution_pauses WHERE run_id = $run;
          UPDATE execution_runs SET outcome = $failed, working_started_at = NULL, queued_after_compaction = NULL,
              working_ms = NULL WHERE run_id = $run;
          """, ("$run", run.ExecutionId), ("$session", run.SessionId), ("$failed", (int)ExecutionOutcome.Failed),
            ("$agentQuestion", (int)InputProvenance.AgentQuestion),
            ("$unstarted", "Interrupted before tool execution; tool was not executed."),
            ("$unknown", "Tool execution interrupted; effects may have occurred. Do not automatically retry."),
            ("$unstartedResult", toolResults.Error("Interrupted before tool execution; tool was not executed.")),
            ("$unknownResult", toolResults.Error("Tool execution interrupted; effects may have occurred. Do not automatically retry.")),
            ("$ask", "ask_agent"), ("$askInterrupted", AskInterrupted), ("$askInterruptedResult", toolResults.Error(AskInterrupted)),
            ("$ended", StorageText.UtcTimestamp()));
        auxiliaryConversations.Retire(transaction, run.ExecutionId, ExecutionOutcome.Failed);
        QueueMissingCompletions(transaction, run.ExecutionId);
        PublishCompletions(transaction, run.SessionId, run.HistoryRevision);
      }
      SessionOperationStorage.RevokeReleasedQueues(database, transaction);
      return true;
    });
  }

  private static ExecutionIdentity ReadIdentity(SqliteDataReader row) =>
      new(row.Guid("session_id"), row.Guid("run_id"), row.Long("history_revision"));

  private bool CheckpointPausedExecution(SqliteTransaction transaction, ExecutionIdentity run, bool interrupted, bool restarting,
      WorkingTimeCheckpoint? checkpoint = null) {
    bool removed = false;
    if (ReadOpenRequest(transaction, run.ExecutionId) is { } request) {
      var retraction = responses.DiscardProvisionalResponse(transaction, run, request);
      if (!retraction.Accepted)
        throw new InvalidOperationException("Could not retract the interrupted provider response.");
      removed = retraction.RemovedEntries;
    }

    // Keep the owning calls of existing children pending, including a child that committed its
    // report just before the process exited. Other unknown effects are recorded, never replayed.
    const string unstarted = "Interrupted before tool execution; tool was not executed.";
    string unknown = interrupted ? InterruptedTool : "Tool execution interrupted; effects may have occurred. Do not automatically retry.";
    var started = database.QuerySingleOrDefault<DateTimeOffset?>(transaction,
        "SELECT working_started_at FROM execution_runs WHERE run_id = $run;",
        row => row.NullableTimestamp("working_started_at"), ("$run", run.ExecutionId));
    TimeSpan elapsed = !restarting && started is { } start ? DateTimeOffset.UtcNow - start : TimeSpan.Zero;
    long elapsedMilliseconds = Math.Max(0L, (long)elapsed.TotalMilliseconds);
    if (!restarting && started is not null && checkpoint is not null) {
      WorkingTimeBuckets.Add(database, transaction, run.SessionId, checkpoint);
      elapsedMilliseconds = checkpoint.Milliseconds;
    }
    database.Execute(transaction, $$"""
      UPDATE execution_tools SET outcome = $failed, interrupted = 1,
          error = CASE WHEN started = 0 THEN $unstarted WHEN name = 'ask_agent' AND $explicit = 0 THEN $ask ELSE $unknown END,
          result_json = CASE WHEN started = 0 THEN $unstartedResult
              WHEN name = 'ask_agent' AND $explicit = 0 THEN $askResult ELSE $unknownResult END,
          ended_at = CASE WHEN started = 1 THEN $ended ELSE NULL END
      WHERE run_id = $run AND result_json IS NULL AND NOT EXISTS (
          SELECT 1 FROM execution_runs parent {{ExecutionPauseStorage.ChildEdges}}
          WHERE parent.run_id = $run AND tool.request_id = execution_tools.request_id
              AND tool.call_id = execution_tools.call_id);
      UPDATE sessions SET completed_working_ms = completed_working_ms + $elapsed,
          working_time_incomplete = max(working_time_incomplete, $unknownDuration) WHERE session_id = $session;
      UPDATE execution_runs SET working_started_at = NULL,
          working_ms = CASE WHEN $unknownDuration THEN NULL ELSE working_ms + $elapsed END
      WHERE run_id = $run;
      """, ExecutionSql.Parameters(run, ("$failed", (int)ExecutionOutcome.Failed), ("$ended", StorageText.UtcTimestamp()),
        ("$explicit", interrupted), ("$elapsed", elapsedMilliseconds),
        ("$unknownDuration", (restarting && started is not null) || (checkpoint is null && elapsed < TimeSpan.Zero)),
        ("$unstarted", unstarted), ("$unstartedResult", toolResults.Error(unstarted)),
        ("$unknown", unknown), ("$unknownResult", toolResults.Error(unknown)),
        ("$ask", AskInterrupted), ("$askResult", toolResults.Error(AskInterrupted))));
    auxiliaryConversations.Retire(transaction, run.ExecutionId, ExecutionOutcome.Failed,
        keepParentUnsettled: true, interrupted: interrupted);
    QueueMissingCompletions(transaction, run.ExecutionId);
    PublishCompletions(transaction, run.SessionId, run.HistoryRevision);
    return removed;
  }

  internal const string InterruptedTool = "interrupted; may or may not have run";

  // Questions are in-memory only, so a restart discards every outstanding ask and its question.
  private const string AskInterrupted =
      "Interrupted by backend shutdown before an answer arrived; the question was discarded. Ask again if still needed.";

  // Synthetic interruption results need the same one-event guarantee as real completions.
  private void QueueMissingCompletions(SqliteTransaction transaction, Guid executionId) {
    var missing = database.Query(transaction, """
      SELECT t.request_id, t.call_id FROM execution_tools t JOIN execution_requests q ON q.request_id = t.request_id
      WHERE t.run_id = $run AND t.background = 1 AND t.started = 1 AND t.result_json IS NOT NULL
          AND NOT EXISTS (SELECT 1 FROM execution_tool_completions c
              WHERE c.request_id = t.request_id AND c.call_id = t.call_id)
      ORDER BY q.request_index, t.call_index;
      """, row => (RequestId: row.Guid("request_id"), CallId: row.String("call_id")), ("$run", executionId));
    foreach (var call in missing)
      database.Execute(transaction, """
        INSERT INTO execution_tool_completions (
            completion_id, session_id, history_revision, request_id, call_id, created_at)
        SELECT $completion, r.session_id, r.history_revision, t.request_id, t.call_id, t.ended_at
        FROM execution_tools t JOIN execution_runs r ON r.run_id = t.run_id
        WHERE t.request_id = $request AND t.call_id = $call;
        """, ("$completion", Guid.NewGuid()), ("$request", call.RequestId), ("$call", call.CallId));
  }

  // Never append behind a streaming text tail: publication and input delivery are separate.
  private void PublishCompletions(SqliteTransaction transaction, Guid sessionId, long revision, Guid? emptyRequest = null) {
    database.Execute(transaction, $"""
      INSERT INTO execution_messages (
          session_id, history_revision, run_id, role, message_id, request_id, created_at, call_id, tool_name)
      SELECT c.session_id, c.history_revision, t.run_id, {(int)TranscriptEntryKind.ToolCompletion},
          c.completion_id, c.request_id, c.created_at, c.call_id, t.name
      FROM execution_tool_completions c JOIN execution_tools t ON t.request_id = c.request_id AND t.call_id = c.call_id
      WHERE c.session_id = $session AND c.history_revision = $revision AND c.published = 0
          AND NOT EXISTS (SELECT 1 FROM execution_requests q JOIN execution_runs r ON r.run_id = q.run_id
              WHERE r.session_id = $session AND r.history_revision = $revision AND q.outcome IS NULL
                  AND ($claim IS NULL OR q.request_id <> $claim OR q.next_chunk_index <> 0 OR q.response_final <> 0))
      ORDER BY c.ordinal;
      UPDATE execution_tool_completions SET published = 1
      WHERE session_id = $session AND history_revision = $revision AND published = 0
          AND EXISTS (SELECT 1 FROM execution_messages m
              WHERE m.role = {(int)TranscriptEntryKind.ToolCompletion} AND m.message_id = completion_id);
      """, ("$session", sessionId), ("$revision", revision), ("$claim", emptyRequest));
  }

  internal SessionExecutionResult? ReadSettlement(Guid sessionId, Guid executionId) => database.Read(transaction =>
    database.QuerySingleOrDefault<SessionExecutionResult?>(transaction, $"""
      SELECT r.outcome,
          COALESCE((SELECT substr(q.error, 1, 1024) FROM execution_requests q
              WHERE q.run_id = r.run_id AND q.outcome = {(int)ExecutionOutcome.Failed}
              ORDER BY q.request_index DESC LIMIT 1), substr(r.error, 1, 1024)) AS error
      FROM execution_runs r WHERE r.session_id = $session AND r.run_id = $run;
      """, row => {
        if (row.NullableInt("outcome") is not { } outcome)
          return null;
        return new(executionId, (ExecutionOutcome)outcome,
            (ExecutionOutcome)outcome == ExecutionOutcome.Failed ? row.NullableString("error") : null);
      }, ("$session", sessionId), ("$run", executionId)));

  // A settled subagent's report is the ordered output text of its last completed request only.
  internal string ReadFinalReport(Guid sessionId, Guid runId) => database.Read(transaction =>
    string.Concat(database.Query(transaction, $"""
      SELECT o.text_utf8 FROM execution_output o
      JOIN execution_requests q ON q.request_id = o.request_id
      JOIN execution_runs r ON r.run_id = q.run_id
      WHERE r.session_id = $session AND q.run_id = $run AND q.outcome = {(int)ExecutionOutcome.Completed}
          AND q.request_index = (SELECT MAX(request_index) FROM execution_requests
              WHERE run_id = $run AND outcome = {(int)ExecutionOutcome.Completed})
      ORDER BY o.chunk_index;
      """, row => StorageText.StrictUtf8.GetString((byte[])row["text_utf8"]),
      ("$session", sessionId), ("$run", runId))));

  private static (ExecutionOutcome Outcome, bool AlreadySettled, string? Error, DateTimeOffset? StartedAt)? ChooseFinalOutcome(
      RunFinishState? state, ExecutionOutcome driverOutcome) {
    if (state is null)
      return null;

    if (state.Outcome is { } settled)
      return (settled, AlreadySettled: true, settled == ExecutionOutcome.Failed ? state.Error : null, null);

    if (state.StopRequested)
      return (ExecutionOutcome.Cancelled, AlreadySettled: false, null, state.StartedAt);

    if (driverOutcome != ExecutionOutcome.Completed)
      return (driverOutcome, AlreadySettled: false,
          driverOutcome == ExecutionOutcome.Failed ? state.Error : null, state.StartedAt);

    if (state.IsCompaction)
      return state.AuxiliaryWorkPending ? null : (driverOutcome, AlreadySettled: false, null, state.StartedAt);

    if (state.LastOutcome is not { } outcome)
      return null;

    if (outcome == ExecutionOutcome.Completed && (state.PendingInputs || state.MissingResults
        || state.AuxiliaryWorkPending || state.NeedsToolContinuation))
      return null;

    return (outcome, AlreadySettled: false, outcome == ExecutionOutcome.Failed ? state.Error : null, state.StartedAt);
  }

  // Facts used to decide whether an execution can finish before changing stored state.
  private sealed record RunFinishState(ExecutionOutcome? Outcome, bool StopRequested, ExecutionOutcome? LastOutcome,
      bool PendingInputs, bool MissingResults, bool NeedsToolContinuation, bool AuxiliaryWorkPending,
      bool IsCompaction, string? Error, DateTimeOffset? StartedAt);
}
