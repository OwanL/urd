using System.Globalization;
using Urd.Core.Compaction;
using Urd.Core.Execution;
using Urd.Core.Preferences;
using Urd.Core.Providers;
using Urd.Core.Sessions;
using Urd.Core.Storage;

namespace Urd.Server;

// Primary chats use the same admission, revision and lifecycle checks as the browser.
internal sealed class SessionCommands(SessionManager sessions, UrdStore store, ModelSelector models, PreferenceManager preferences) {
  private const string SelectionHelp = "Uses the chat's model, or the profile's last chat model for a new chat. " +
      "Use --bucket small, medium or large to pick a random available model from that bucket.";

  [Command("sessions list", "List up to 60 primary chats, newest first. Pass nextCursor as --cursor to read older chats.")]
  public async Task<object> List(CancellationToken cancellation, string? cursor = null) {
    SessionIdPage page = await sessions.ListPrimaryIdsAsync(cursor, cancellation);
    return new { sessions = store.Sessions.ReadSummaries(page), page.NextCursor };
  }

  [Command("sessions create", "Create an empty chat. --directory must be an existing absolute directory; defaults to the profile setting.")]
  public async Task<object> Create(string? directory = null) {
    PrimarySession session = await sessions.CreatePrimaryAsync(directory);
    return new { sessionId = session.Id, session.WorkingDirectory };
  }

  [Command("sessions rename", "Set a one-line title (1–30 characters). Skips automatic naming unless already in progress, then waits. Duplicates get a numbered suffix.")]
  public async Task<object> Rename(Guid id, string title, CancellationToken cancellation) {
    if (!TitleGenerator.IsValid(title))
      throw new CliException("Use 1–30 characters on one line, without leading or trailing whitespace.");
    PrimarySession session = await FindAsync(id, cancellation);
    return new { sessionId = id, title = await session.RenameAsync(title, cancellation) };
  }

  [Command("sessions send", "Submit a prompt now. Acceptance does not mean the model has replied. " + SelectionHelp)]
  public async Task<object> Send(Guid id, string prompt, CancellationToken cancellation, string? bucket = null) {
    var (session, submission) = await PreparePromptAsync(id, prompt, bucket, cancellation);
    UserMessageReceipt receipt = await session.SubmitUserMessageAsync(submission);
    if (receipt.Acceptance != MessageAcceptance.Accepted)
      throw new CliException($"Prompt refused: {receipt.RefusalReason}.", 1);
    return new { receipt.SessionId, submission.SubmissionId, receipt.Acceptance, receipt.ExecutionId };
  }

  [Command("sessions queue", "Save a prompt to the chat's queue. It may join a running turn; queueing is not delivery. " + SelectionHelp)]
  public async Task<object> Queue(Guid id, string prompt, CancellationToken cancellation, string? bucket = null) {
    var (session, submission) = await PreparePromptAsync(id, prompt, bucket, cancellation);
    PromptQueueReceipt receipt = await session.QueuePromptAsync(submission);
    return new { receipt.SessionId, submission.SubmissionId, receipt.Status };
  }

  private async Task<(PrimarySession, UserMessageSubmission)> PreparePromptAsync(Guid id, string prompt,
      string? bucket, CancellationToken cancellation) {
    if (string.IsNullOrWhiteSpace(prompt))
      throw new CliException("Supply a nonempty prompt.");
    PrimarySession session = await FindAsync(id, cancellation);
    SessionSnapshot snapshot = await session.ReadSnapshotAsync(cancellation);
    LlmSelection selection = bucket is null
        ? snapshot.QueuedInputLlmSelection ?? snapshot.LatestLlmSelection ?? store.Sessions.ReadLatestHumanSelection()
            ?? throw new CliException("No previous chat model. Use --bucket small, medium or large.", 1)
        : await models.ResolveAsync(ModelSelector.ParseBucket(bucket), preferences.Read(), cancellation);
    return (session, new(Guid.NewGuid(), snapshot.HistoryRevision, prompt, selection));
  }

  [Command("sessions stop", "Interrupt the current execution or end a paused one. A requested stop has not yet settled.")]
  public async Task<StopReceipt> Stop(Guid id, CancellationToken cancellation) {
    PrimarySession session = await FindAsync(id, cancellation);
    SessionSnapshot snapshot = await session.ReadSnapshotAsync(cancellation);
    if (snapshot.UnsettledExecutionId is not { } execution || snapshot.StopAction is not { } action)
      throw new CliException("No execution is available to stop.", 1);
    Guid? resume = snapshot.PendingResumeOperationId ?? snapshot.ActiveResumeOperationId;
    StopReceipt receipt = await session.RequestStopAsync(execution, action,
        action == StopAction.Interrupt ? resume : null, action == StopAction.EndPaused ? snapshot.InterruptId : null);
    if (receipt.Status is not (StopStatus.Requested or StopStatus.Settled))
      throw new CliException($"Stop not applied: {receipt.Status}. Check the current execution.", 1);
    return receipt;
  }

  [Command("sessions compact", "Start or queue history compaction with an optional --focus. Returns before completion.")]
  public async Task<CompactionReceipt> Compact(Guid id, CancellationToken cancellation, string? focus = null) {
    PrimarySession session = await FindAsync(id, cancellation);
    SessionSnapshot snapshot = await session.ReadSnapshotAsync(cancellation);
    if (!snapshot.CanCompact || snapshot.LatestLlmSelection is not { } selection)
      throw new CliException(snapshot.CompactionUnavailableReason ?? "No chat model for compaction.", 1);
    return await session.CompactAsync(new(Guid.NewGuid(), snapshot.HistoryRevision, selection, focus))
        ?? throw new CliException("Session changed. Check its state before requesting compaction again.", 1);
  }

  [Command("sessions snooze", "Snooze an idle chat until 9 am tomorrow (server time), or for --minutes 1–525600. Restore early in the UI.")]
  public async Task<object> Snooze(Guid id, CancellationToken cancellation, string? minutes = null) {
    DateTimeOffset until;
    if (minutes is null)
      until = DateTime.Today.AddDays(1).AddHours(9);
    else if (int.TryParse(minutes, NumberStyles.None, CultureInfo.InvariantCulture, out int duration) && duration is > 0 and <= 525600)
      until = DateTimeOffset.UtcNow.AddMinutes(duration);
    else
      throw new CliException("Use --minutes with a whole number from 1 to 525600.");
    until = DateTimeOffset.FromUnixTimeMilliseconds(until.ToUnixTimeMilliseconds());
    SessionSnoozeStatus status = await sessions.SetSnoozeAsync(id, until, null, cancellation);
    if (status == SessionSnoozeStatus.Conflict)
      throw new CliException("The chat has pending work or is already snoozed.", 1);
    return new { sessionId = id, until };
  }

  [Command("sessions close", "Permanently delete an idle chat and its subagents without confirmation. This is unrecoverable.")]
  public async Task<object> Close(Guid id, CancellationToken cancellation) {
    SessionCloseStatus status = await sessions.ClosePrimaryAsync(id, cancellation);
    if (status == SessionCloseStatus.NotFound)
      throw new KeyNotFoundException();
    if (status == SessionCloseStatus.Busy)
      throw new CliException("The chat is busy and was not closed.", 1);
    return new { sessionId = id, status };
  }

  private async Task<PrimarySession> FindAsync(Guid id, CancellationToken cancellation) =>
      await sessions.FindPrimaryAsync(id, cancellation) ?? throw new KeyNotFoundException();
}
