using Microsoft.Data.Sqlite;
using Urd.Core.Execution;
using Urd.Core.Providers;
using Urd.Core.Security;
using Urd.Core.Sessions;

namespace Urd.Core.Storage;

// The queue has its own saved receipt: accepting a prompt here does not admit it to a run.
internal sealed class PromptQueueStorage(Database database, UserMessageStorage messages,
    IProfileSecretProtector secrets, ProviderStorage providers) {
  internal const string Schema = """
      CREATE TABLE prompt_queue (
          ordinal INTEGER PRIMARY KEY AUTOINCREMENT,
          session_id TEXT NOT NULL REFERENCES sessions(session_id) ON DELETE CASCADE,
          input_id TEXT NOT NULL,
          expected_history_revision INTEGER NOT NULL CHECK (expected_history_revision >= 0),
          original_text_utf8 BLOB NOT NULL,
          llm_selection_json TEXT NOT NULL,
          image_ids_json TEXT,
          admission INTEGER NOT NULL DEFAULT 0 CHECK (admission IN (0, 1, 2)),
          UNIQUE (session_id, input_id)
      ) STRICT;
      CREATE INDEX prompt_queue_order ON prompt_queue(session_id, ordinal) WHERE admission = 0;
      """;

  internal (PromptQueueReceipt Receipt, bool Inserted) Enqueue(Guid sessionId, UserMessageSubmission submission,
      bool executionInterrupted = false) => database.Write(transaction => {
    PromptQueueReceipt? existing = ReadReceipt(transaction, sessionId, submission.SubmissionId);
    if (existing is not null) {
      UserMessageStorage.EnsureSameSubmission(existing.Submission, submission);
      return (existing, false);
    }
    if (messages.HasReceipt(transaction, sessionId, submission.SubmissionId))
      throw new UserMessageConflictException(submission.SubmissionId);
    UserMessageStorage.Validate(sessionId, submission);
    if (string.IsNullOrWhiteSpace(submission.Text) && submission.ImageIds is not { Count: > 0 })
      throw new InvalidSubmissionException("A prompt needs text or an image.");
    messages.ValidateImages(transaction, sessionId, submission.ImageIds, submission.LlmSelection!);
    database.Execute(transaction, """
      INSERT INTO prompt_queue (session_id, input_id, expected_history_revision, original_text_utf8,
          llm_selection_json, image_ids_json)
      VALUES ($session, $input, $revision, $text, $selection, $images);
      """, ("$session", sessionId), ("$input", submission.SubmissionId), ("$revision", submission.ExpectedHistoryRevision),
        ("$text", StorageText.StrictUtf8.GetBytes(submission.Text)), ("$selection", LlmSelectionJson.Write(submission.LlmSelection)),
        ("$images", UserImageIds.Write(submission.ImageIds)));
    // An unseen prompt can arrive after the checkpoint that originally protected it was
    // resumed. Rehold only on its first enqueue, atomically with the queue insertion.
    var operation = new SessionOperation(SessionOperationKind.Prompt, submission.SubmissionId);
    var interrupted = messages.Operations.ReadInterrupt(transaction, sessionId, operation);
    if (interrupted?.Status == OperationInterruptStatus.Requested && !executionInterrupted
        && messages.Operations.ReadQueueHold(transaction, sessionId) is null)
      messages.Operations.HoldQueue(transaction, sessionId);
    return (new PromptQueueReceipt(sessionId, submission, PromptQueueStatus.Queued), true);
  });

  internal PromptQueueReceipt? ReadReceipt(Guid sessionId, Guid submissionId) =>
      database.Read(transaction => ReadReceipt(transaction, sessionId, submissionId));

  private PromptQueueReceipt? ReadReceipt(SqliteTransaction transaction, Guid sessionId, Guid submissionId) =>
      database.QuerySingleOrDefault(transaction, $"""
        SELECT {SubmissionColumns}, CASE
          WHEN p.admission = 2 OR (i.request_id IS NULL AND i.outcome IS NOT NULL) THEN 2
          WHEN {IsQueued} THEN 0 ELSE 1 END AS status
        FROM prompt_queue p LEFT JOIN execution_inputs i USING (session_id, input_id)
        WHERE p.session_id = $session AND p.input_id = $input;
        """, row => new PromptQueueReceipt(sessionId, ReadSubmission(row), (PromptQueueStatus)row.Int("status")),
          ("$session", sessionId), ("$input", submissionId));

  internal IReadOnlyList<QueuedPrompt> ReadEntries(Guid sessionId) => database.Read(transaction =>
    database.Query(transaction, $"""
      SELECT {SubmissionColumns} FROM prompt_queue p LEFT JOIN execution_inputs i USING (session_id, input_id)
      WHERE p.session_id = $session AND ({IsQueued}) ORDER BY p.ordinal;
      """, row => new QueuedPrompt(ReadSubmission(row)), ("$session", sessionId)));

  internal Guid[] ReadWaitingSessions() => database.Read(transaction => database.Query(transaction, """
    SELECT DISTINCT session_id FROM prompt_queue WHERE admission = 0 ORDER BY session_id;
    """, row => row.Guid("session_id")).ToArray());

  internal bool HasWaiting(Guid sessionId) => database.Read(transaction => HasWaiting(transaction, sessionId));

  private bool HasWaiting(SqliteTransaction transaction, Guid sessionId) => database.Scalar<bool>(transaction, """
      SELECT EXISTS (SELECT 1 FROM prompt_queue WHERE session_id = $session AND admission = 0);
      """, ("$session", sessionId));

  internal bool InitialPromptRemoved(Guid sessionId, Guid executionId) => database.Read(transaction =>
      database.Scalar<bool>(transaction, """
        SELECT EXISTS (SELECT 1 FROM execution_runs r JOIN prompt_queue p
            ON p.session_id = r.session_id AND p.input_id = r.input_id
            WHERE r.session_id = $session AND r.run_id = $run AND p.admission = 2);
        """, ("$session", sessionId), ("$run", executionId)));

  // Request claiming also holds the session lock. Removing an already claimed prompt is a no-op.
  internal int Clear(Guid sessionId, Guid? submissionId) => database.Write(transaction => {
    int removed = database.Execute(transaction, $"""
      UPDATE prompt_queue SET admission = 2 WHERE ordinal IN (
          SELECT p.ordinal FROM prompt_queue p LEFT JOIN execution_inputs i USING (session_id, input_id)
          WHERE p.session_id = $session AND ($input IS NULL OR p.input_id = $input) AND ({IsQueued}));
      """, ("$session", sessionId), ("$input", submissionId));
    if (removed != 0)
      database.Execute(transaction, """
        UPDATE execution_inputs SET outcome = $cancelled, not_sent = 0
        WHERE session_id = $session AND request_id IS NULL AND outcome IS NULL
            AND input_id IN (SELECT input_id FROM prompt_queue WHERE session_id = $session AND admission = 2);
        """, ("$session", sessionId), ("$cancelled", (int)ExecutionOutcome.Cancelled));
    return removed;
  });

  internal (UserMessageReceipt? First, bool Promoted, bool More) Admit(Guid sessionId, long revision, Guid? activeRun,
      Guid? generation = null) => database.Write(transaction => Admit(transaction, sessionId, revision, activeRun, generation));

  // Called within the same transaction as pause-resume. The retained admission and queue update
  // either both commit or both roll back, so reopening never sends the same prompt as new work.
  internal (UserMessageReceipt? First, bool Promoted, bool More) Admit(SqliteTransaction transaction, Guid sessionId,
      long revision, Guid? activeRun, Guid? generation = null) {
    if (messages.Operations.ReadQueueHold(transaction, sessionId) is not null)
      return (null, false, true);
    UserMessageReceipt? first = null;
    bool promoted = false;
    // Use the existing per-run steering safety limit. The undispatched queue is separate.
    for (int i = 0; i < UserMessageStorage.DeliveryCapacity; i++) {
      UserMessageSubmission? queued = database.QuerySingleOrDefault(transaction, $"""
        SELECT {SubmissionColumns} FROM prompt_queue p
        WHERE p.session_id = $session AND p.admission = 0 ORDER BY p.ordinal LIMIT 1;
        """, ReadSubmission, ("$session", sessionId));
      if (queued is null)
        return (first, promoted, false);
      // A locked vault is temporary unavailability, not an attempted prompt or a lost sign-in.
      ProviderConnection connection = queued.LlmSelection!.Connection;
      if (connection.Authentication != AuthenticationMethod.None &&
          (!secrets.IsAvailable || providers.CredentialsUnavailable(transaction, connection.Id)))
        return (first, promoted, true);
      UserMessageSubmission submission = queued with { ExpectedHistoryRevision = revision };
      if (messages.TryAdmitQueued(transaction, sessionId, revision, submission, activeRun) is not { } result)
        return (first, promoted, true);
      messages.Operations.RecordPromptDispatch(transaction, sessionId, submission.SubmissionId,
          result.Receipt.ExecutionId!.Value, generation);
      first ??= result.Receipt;
      promoted |= result.Promoted;
      database.Execute(transaction, """
        UPDATE prompt_queue SET admission = 1 WHERE session_id = $session AND input_id = $input;
        """, ("$session", sessionId), ("$input", submission.SubmissionId));
      if (activeRun is null)
        break; // The new run must install its driver before admitting its steering inputs.
    }
    return (first, promoted, HasWaiting(transaction, sessionId));
  }

  // Move only inputs that never belonged to a request back to the queue, keeping their IDs and order.
  // A terminal failure must not retry the initiating prompt if it failed even before claiming it.
  internal static void RequeueUnclaimed(Database database, SqliteTransaction transaction, Guid executionId,
      bool includeInitiator = true) {
    var prompts = database.Query(transaction, """
      SELECT p.session_id, p.input_id, r.input_id IS p.input_id AS initiator
      FROM execution_inputs i JOIN prompt_queue p USING (session_id, input_id)
      JOIN execution_runs r ON r.run_id = i.run_id
      WHERE i.run_id = $run AND i.request_id IS NULL AND i.outcome IS NULL AND p.admission = 1
          AND ($includeInitiator OR r.input_id IS NOT p.input_id)
          AND NOT EXISTS (SELECT 1 FROM execution_messages m WHERE m.session_id = p.session_id AND m.input_id = p.input_id);
      """, row => (Session: row.Guid("session_id"), Input: row.Guid("input_id"), Initiator: row.Bool("initiator")),
        ("$run", executionId), ("$includeInitiator", includeInitiator));
    foreach (var (sessionId, submissionId, initiator) in prompts) {
      if (initiator) {
        // A user-input run needs its original selection and an input decision even after it ends.
        // Keep those facts on the historical run under a private ID, freeing the real queue ID.
        database.Execute(transaction, """
          INSERT INTO input_decisions (session_id, input_id, expected_history_revision, original_text_utf8,
              image_ids_json, superseded, decision, run_id, refusal_reason, llm_selection_json)
          SELECT session_id, $historical, expected_history_revision, original_text_utf8,
              image_ids_json, superseded, decision, run_id, refusal_reason, llm_selection_json
          FROM input_decisions WHERE session_id = $session AND input_id = $input;
          UPDATE execution_runs SET input_id = $historical
          WHERE session_id = $session AND run_id = $run AND input_id = $input;
          """, ("$session", sessionId), ("$input", submissionId), ("$run", executionId), ("$historical", Guid.NewGuid()));
      }
      database.Execute(transaction, """
        DELETE FROM execution_inputs WHERE session_id = $session AND input_id = $input;
        DELETE FROM input_decisions WHERE session_id = $session AND input_id = $input;
        UPDATE prompt_queue SET admission = 0 WHERE session_id = $session AND input_id = $input;
        """, ("$session", sessionId), ("$input", submissionId));
    }
  }

  private const string SubmissionColumns = "p.input_id, p.expected_history_revision, p.original_text_utf8, p.llm_selection_json, p.image_ids_json";
  private const string IsQueued = "p.admission = 0 OR (p.admission = 1 AND i.input_id IS NOT NULL AND i.outcome IS NULL AND i.request_id IS NULL)";

  private static UserMessageSubmission ReadSubmission(SqliteDataReader row) => new(row.Guid("input_id"),
      row.Long("expected_history_revision"), StorageText.StrictUtf8.GetString((byte[])row["original_text_utf8"]),
      LlmSelectionJson.Read(row.String("llm_selection_json")), UserImageIds.Read(row.NullableString("image_ids_json")));
}
