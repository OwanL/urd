using Microsoft.Data.Sqlite;
using Urd.Core.Context;
using Urd.Core.Execution;
using Urd.Core.Providers;
using Urd.Core.Sessions;

namespace Urd.Core.Storage;

internal enum InputProvenance { Human, AgentQuestion, InheritedContext, AgentAssignment }

// Retains idempotent message acceptances/refusals and submits each accepted message with its execution.
internal sealed class UserMessageStorage(Database database, SessionStorage sessions) {
  private const int MaxImagesPerMessage = 8;
  internal const int DeliveryCapacity = 8;
  internal SessionOperationStorage Operations { get; } = new(database);
  internal (UserMessageReceipt Receipt, bool NewlyAccepted, bool Promoted) Submit(
      Guid sessionId, long historyRevision, UserMessageSubmission submission, bool accepting, Guid proposedExecutionId,
      Guid? activeExecutionId = null, InputProvenance provenance = InputProvenance.Human, Guid? senderSessionId = null) {
    ArgumentNullException.ThrowIfNull(submission);
    return database.Write(transaction => Submit(transaction, sessionId, historyRevision, submission,
        accepting, proposedExecutionId, activeExecutionId, provenance, senderSessionId));
  }

  internal (UserMessageReceipt Receipt, bool NewlyAccepted, bool Promoted) Submit(SqliteTransaction transaction,
      Guid sessionId, long historyRevision, UserMessageSubmission submission, bool accepting, Guid proposedExecutionId,
      Guid? activeExecutionId = null, InputProvenance provenance = InputProvenance.Human, Guid? senderSessionId = null) =>
      Submit(transaction, sessionId, historyRevision, submission, accepting, proposedExecutionId, activeExecutionId,
          provenance, senderSessionId, fromQueue: false)!.Value;

  internal (UserMessageReceipt Receipt, bool NewlyAccepted, bool Promoted)? TryAdmitQueued(SqliteTransaction transaction,
      Guid sessionId, long historyRevision, UserMessageSubmission submission, Guid? activeExecutionId) =>
      Submit(transaction, sessionId, historyRevision, submission, accepting: true, Guid.NewGuid(), activeExecutionId,
          InputProvenance.Human, senderSessionId: null, fromQueue: true);

  private (UserMessageReceipt Receipt, bool NewlyAccepted, bool Promoted)? Submit(SqliteTransaction transaction,
      Guid sessionId, long historyRevision, UserMessageSubmission submission, bool accepting, Guid proposedExecutionId,
      Guid? activeExecutionId, InputProvenance provenance, Guid? senderSessionId, bool fromQueue) {
    UserMessageReceipt? retained = ReadReceipt(sessionId, submission.SubmissionId, transaction);
    if (retained is not null) {
      EnsureSameSubmission(retained.Submission, submission);
      return (retained, false, false);
    }

    if (!fromQueue && database.Scalar<bool>(transaction, """
        SELECT EXISTS (SELECT 1 FROM prompt_queue WHERE session_id = $session AND input_id = $input);
        """, ("$session", sessionId), ("$input", submission.SubmissionId)))
      throw new UserMessageConflictException(submission.SubmissionId);
    Validate(sessionId, submission);
    ValidateImages(transaction, sessionId, submission.ImageIds, submission.LlmSelection!,
        inherited: provenance == InputProvenance.InheritedContext);
    long actualRevision = ReadRevision(transaction, sessionId);
    ActiveRun? active = database.QuerySingleOrDefault(transaction, """
      SELECT r.run_id, r.kind, r.stopping, r.llm_selection_json, q.run_id AS queued_run,
          q.llm_selection_json AS queued_selection
      FROM execution_runs r LEFT JOIN execution_runs q ON q.queued_after_compaction = r.run_id AND q.outcome IS NULL
      WHERE r.session_id = $session AND r.outcome IS NULL AND r.queued_after_compaction IS NULL;
      """, row => new ActiveRun(row.Guid("run_id"), row.Int("kind") == (int)ExecutionRunKind.Compaction,
          row.Bool("stopping"), row.NullableString("llm_selection_json"), row.NullableGuid("queued_run"),
          row.NullableString("queued_selection")),
        ("$session", sessionId));
    if (fromQueue && active?.IsCompaction == true)
      return null;
    Guid? compactionId = active is { IsCompaction: true } ? active.Id : null;
    Guid? deliveryRun = active?.DeliveryId;
    MessageRefusalReason? refusal = DecideRefusal(transaction, actualRevision, historyRevision, submission,
        accepting, active, activeExecutionId, provenance);
    if (refusal is { } reason) {
      if (fromQueue)
        return null;
      var refused = new UserMessageReceipt(sessionId, submission, MessageAcceptance.Refused, reason, null);
      InsertReceipt(transaction, refused);
      return (refused, false, false);
    }

    Guid executionId = deliveryRun ?? proposedExecutionId;
    if (executionId == Guid.Empty)
      throw new ArgumentException("Execution ID cannot be empty.", nameof(proposedExecutionId));

    var accepted = new UserMessageReceipt(sessionId, submission, MessageAcceptance.Accepted, null, executionId);
    InsertReceipt(transaction, accepted);
    if (deliveryRun is null) {
      database.Execute(transaction, """
        INSERT INTO execution_runs (session_id, run_id, history_revision, input_id, kind,
            llm_selection_json, working_started_at, queued_after_compaction, working_ms)
        VALUES ($session, $run, $revision, $input, $kind, $selection, $started, $compaction, 0);
        """,
          ("$session", sessionId), ("$run", executionId),
          ("$revision", actualRevision), ("$input", submission.SubmissionId),
          ("$kind", (int)ExecutionRunKind.UserInput),
          ("$selection", LlmSelectionJson.Write(submission.LlmSelection)),
          ("$started", compactionId is null ? StorageText.UtcTimestamp() : null), ("$compaction", compactionId));
    }

    database.Execute(transaction, """
      INSERT INTO execution_inputs (session_id, input_id, run_id, provenance, sender_session_id)
      VALUES ($session, $input, $run, $provenance, $sender);
      """,
        ("$session", sessionId), ("$run", executionId), ("$input", submission.SubmissionId),
        ("$provenance", (int)provenance), ("$sender", senderSessionId));
    bool promoted = provenance == InputProvenance.Human && sessions.PromotePreparation(transaction, sessionId);
    return (accepted, true, promoted);
  }

  // Commit the quoted context, its child-scoped attachments and the assignment together.
  internal Guid AdmitAssignment(Guid sessionId, long revision, string task, SubagentContextInput? context,
      LlmSelection selection, Guid parentSessionId, bool accepting) => database.Write(transaction => {
    Guid executionId = Guid.NewGuid();
    if (context is not null) {
      IReadOnlyList<Guid> images = UserImageStorage.CopyToChild(database, transaction, parentSessionId, sessionId, context.ImageIds);
      Admit(context.Text, InputProvenance.InheritedContext, null, images);
    }
    Admit(task, InputProvenance.AgentAssignment, context is null ? null : executionId);
    return executionId;

    void Admit(string text, InputProvenance provenance, Guid? activeExecutionId, IReadOnlyList<Guid>? images = null) {
      var input = new UserMessageSubmission(Guid.NewGuid(), revision, text, selection, images);
      UserMessageReceipt receipt = Submit(transaction, sessionId, revision, input, accepting, executionId,
          activeExecutionId, provenance, parentSessionId).Receipt;
      if (receipt.Acceptance != MessageAcceptance.Accepted)
        throw new InvalidOperationException($"The assignment was refused ({receipt.RefusalReason}).");
    }
  });

  // Writes one agent question into the request presenting it: an accepted decision on the run's own
  // selection and an input already claimed by that request, attributed to the asking session.
  internal void InsertPresentedQuestion(SqliteTransaction transaction, ExecutionIdentity run, Guid requestId,
      QuestionPresentation question) {
    if (database.Execute(transaction, """
      INSERT INTO input_decisions (
          session_id, input_id, expected_history_revision, original_text_utf8, decision, run_id, llm_selection_json)
      SELECT r.session_id, $input, r.history_revision, $text, $accepted, r.run_id,
          COALESCE(r.llm_selection_json, d.llm_selection_json)
      FROM execution_runs r LEFT JOIN input_decisions d ON d.session_id = r.session_id AND d.input_id = r.input_id
      WHERE r.session_id = $session AND r.run_id = $run;
      INSERT INTO execution_inputs (session_id, input_id, run_id, request_id, provenance, sender_session_id)
      VALUES ($session, $input, $run, $request, $provenance, $sender);
      """,
        ("$session", run.SessionId), ("$run", run.ExecutionId), ("$request", requestId),
        ("$input", question.QuestionId), ("$text", StorageText.StrictUtf8.GetBytes(question.Prompt)),
        ("$accepted", (int)MessageAcceptance.Accepted), ("$provenance", (int)InputProvenance.AgentQuestion),
        ("$sender", question.SenderId)) != 2)
      throw new InvalidOperationException("The presented question could not be saved.");
  }

  internal UserMessageReceipt? ReadReceipt(Guid sessionId, Guid submissionId)
      => database.Read(transaction => ReadReceipt(sessionId, submissionId, transaction));

  internal (string? Text, UserImage[] Images)? ReadPresentationSource(Guid sessionId, Guid submissionId, int maxBytes) =>
      database.Read<(string? Text, UserImage[] Images)?>(transaction => {
        var source = database.QuerySingleOrDefault(transaction, """
            SELECT CASE WHEN length(original_text_utf8) <= $max THEN original_text_utf8 ELSE NULL END AS text,
                image_ids_json
            FROM input_decisions
            WHERE session_id = $session AND input_id = $input AND decision = $accepted AND superseded = 0;
            """, row => (
                Text: row["text"] is DBNull ? null : StorageText.StrictUtf8.GetString((byte[])row["text"]),
                ImageIds: UserImageIds.Read(row.NullableString("image_ids_json")) ?? []),
            ("$max", maxBytes), ("$session", sessionId), ("$input", submissionId),
            ("$accepted", (int)MessageAcceptance.Accepted));
        if (source.ImageIds is null)
          return null;
        UserImage[] images = source.ImageIds.Select(id => UserImageStorage.Find(database, transaction, sessionId, id)
            ?? throw new InvalidDataException("An accepted user image is missing.")).ToArray();
        return (source.Text, images);
      });

  private UserMessageReceipt? ReadReceipt(Guid sessionId, Guid submissionId, SqliteTransaction transaction) =>
      database.QuerySingleOrDefault(transaction, """
        SELECT expected_history_revision, original_text_utf8, decision, run_id, refusal_reason, llm_selection_json,
            superseded, image_ids_json
        FROM input_decisions
        WHERE session_id = $session AND input_id = $input;
        """, row => {
        if (row.Bool("superseded"))
          throw new UserMessageConflictException(submissionId);
        LlmSelection selection = LlmSelectionJson.Read(row.String("llm_selection_json"))
            ?? throw new InvalidOperationException("The retained receipt has no LLM selection.");
        var original = new UserMessageSubmission(submissionId, row.Long("expected_history_revision"),
            StorageText.StrictUtf8.GetString((byte[])row["original_text_utf8"]), selection,
            UserImageIds.Read(row.NullableString("image_ids_json")));
        return new UserMessageReceipt(sessionId, original, (MessageAcceptance)row.Int("decision"),
            (MessageRefusalReason?)row.NullableInt("refusal_reason"), row.NullableGuid("run_id"));
      }, ("$session", sessionId), ("$input", submissionId));

  private long ReadRevision(SqliteTransaction transaction, Guid sessionId) =>
      database.Scalar<long?>(transaction, "SELECT history_revision FROM sessions WHERE session_id = $session;", ("$session", sessionId))
          ?? throw new KeyNotFoundException($"Session {sessionId} does not exist.");

  private MessageRefusalReason? DecideRefusal(SqliteTransaction transaction, long actualRevision, long historyRevision,
      UserMessageSubmission submission, bool accepting, ActiveRun? active, Guid? ownedRun, InputProvenance provenance) {
    if (!accepting || active?.Stopping == true)
      return MessageRefusalReason.Stopping;
    if (actualRevision != historyRevision || submission.ExpectedHistoryRevision != actualRevision)
      return MessageRefusalReason.StaleRevision;
    if (active is null)
      return null;
    if (active.Id != ownedRun || (active.IsCompaction && provenance != InputProvenance.Human))
      return MessageRefusalReason.Capacity;
    if (active.DeliveryId is { } deliveryRun && database.Scalar<long>(transaction,
        "SELECT COUNT(*) FROM execution_inputs WHERE run_id = $run AND outcome IS NULL;", ("$run", deliveryRun)) >= DeliveryCapacity)
      return MessageRefusalReason.Capacity;
    if (active.IsCompaction && active.QueuedId is null)
      return null;
    string? selection = active.IsCompaction ? active.QueuedSelection : active.Selection;
    return LlmSelectionJson.SameOperation(LlmSelectionJson.Read(selection), submission.LlmSelection)
        ? null : MessageRefusalReason.SelectionLocked;
  }

  private sealed record ActiveRun(Guid Id, bool IsCompaction, bool Stopping, string? Selection, Guid? QueuedId,
      string? QueuedSelection) {
    internal Guid? DeliveryId => IsCompaction ? QueuedId : Id;
  }

  private void InsertReceipt(SqliteTransaction transaction, UserMessageReceipt receipt) {
    // Length-bearing UTF-8 bytes preserve embedded NUL as well as exact Unicode.
    if (database.Execute(transaction, """
      INSERT INTO input_decisions (
          session_id, input_id, expected_history_revision, original_text_utf8, decision, run_id, refusal_reason,
          llm_selection_json, image_ids_json)
      SELECT session_id, $input, $revision, $text, $decision, $run, $reason, $selection, $images
      FROM sessions WHERE session_id = $session;
      """,
        ("$session", receipt.SessionId),
        ("$input", receipt.Submission.SubmissionId),
        ("$revision", receipt.Submission.ExpectedHistoryRevision),
        ("$text", StorageText.StrictUtf8.GetBytes(receipt.Submission.Text)),
        ("$decision", (int)receipt.Acceptance),
        ("$run", receipt.ExecutionId),
        ("$reason", receipt.RefusalReason is { } reason ? (int)reason : null),
        ("$selection", LlmSelectionJson.Write(receipt.Submission.LlmSelection)),
        ("$images", UserImageIds.Write(receipt.Submission.ImageIds))) == 0)
      throw new KeyNotFoundException($"Session {receipt.SessionId} does not exist.");
  }

  internal bool HasReceipt(Guid sessionId, Guid submissionId) =>
      database.Read(transaction => HasReceipt(transaction, sessionId, submissionId));

  internal bool HasReceipt(SqliteTransaction transaction, Guid sessionId, Guid submissionId) =>
      database.Scalar<bool>(transaction, """
        SELECT EXISTS (SELECT 1 FROM input_decisions WHERE session_id = $session AND input_id = $input);
        """, ("$session", sessionId), ("$input", submissionId));

  internal static void EnsureSameSubmission(UserMessageSubmission original, UserMessageSubmission submission) {
    if (original with { ImageIds = null } != submission with { ImageIds = null }
        || !(original.ImageIds ?? []).SequenceEqual(submission.ImageIds ?? []))
      throw new UserMessageConflictException(submission.SubmissionId);
  }

  internal void ValidateImages(SqliteTransaction transaction, Guid sessionId,
      IReadOnlyList<Guid>? imageIds, LlmSelection selection, bool inherited = false) {
    if (imageIds is not { Count: > 0 })
      return;
    if (!selection.SupportsImages)
      throw new InvalidSubmissionException("The selected model does not support images.", nameof(selection));
    if (!inherited && imageIds.Count > MaxImagesPerMessage)
      throw new InvalidSubmissionException($"A message can include at most {MaxImagesPerMessage} images.", nameof(imageIds));
    if (imageIds.Distinct().Count() != imageIds.Count)
      throw new InvalidSubmissionException("An image ID may only appear once per message.", nameof(imageIds));

    foreach (Guid imageId in imageIds) {
      if (imageId == Guid.Empty || !database.Scalar<bool>(transaction, """
          SELECT EXISTS (SELECT 1 FROM user_images WHERE session_id = $session AND image_id = $image);
          """, ("$session", sessionId), ("$image", imageId)))
        throw new InvalidSubmissionException("An image does not belong to this session.", nameof(imageIds));
    }
  }

  internal static void Validate(Guid sessionId, UserMessageSubmission submission) {
    if (sessionId == Guid.Empty)
      throw new InvalidSubmissionException("Session ID cannot be empty.", nameof(sessionId));

    if (submission.SubmissionId == Guid.Empty)
      throw new InvalidSubmissionException("Submission ID cannot be empty.", nameof(submission));

    if (submission.LlmSelection is not { Connection: not null } selection)
      throw new InvalidSubmissionException("An LLM selection and connection are required.", nameof(submission));

    try {
      selection.Validate();
      ArgumentOutOfRangeException.ThrowIfNegative(submission.ExpectedHistoryRevision);
      _ = StorageText.StrictUtf8.GetByteCount(submission.Text);
    } catch (ArgumentException failure) {
      throw new InvalidSubmissionException(failure);
    }
  }
}
