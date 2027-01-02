using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using Urd.Core.Context;
using Urd.Core.Concurrency;
using Urd.Core.Compaction;
using Urd.Core.Execution;
using Urd.Core.Storage;
using Urd.Core.Providers;
using Urd.Core.Preferences;
using Urd.Core.Tools;
using Urd.Core.Usage;

namespace Urd.Core.Sessions;

// A snooze can expire while the caller waits for the database writer.
internal readonly record struct WorkAvailability(bool Enabled, DateTimeOffset? SnoozedUntil) {
  internal bool IsAvailable => Enabled && !IsSnoozed(SnoozedUntil);
  internal static bool IsSnoozed(DateTimeOffset? until) => until > DateTimeOffset.UtcNow;
}

// Owns session identity and admission. Collaborators share its session lock;
// transcript source assembly, LLM work and cleanup joins run outside it.
public abstract partial class SessionBase {
  private readonly UrdStore store;
  private readonly PreferenceManager preferences;
  private readonly ModelSelector? modelSelector;
  private readonly ModelBucket? subagentBucket;
  private readonly SessionInputs inputs;
  private readonly ManualCompaction manualCompaction;
  private readonly MessageEditing messageEditing;
  private readonly IChatProcesses? processes;
  private readonly SessionExecutionController executionController;
  private readonly AsyncLock sessionLock = new();
  private readonly SessionNotifications notifications;
  private readonly SessionStatus status;
  private readonly SessionManager? manager;
  private bool completionPending;
  private bool acceptingUserMessages = true;
  private volatile bool closed;
  private TaskCompletionSource? closeCleanup;
  private bool needsAttention;
  private bool? hasAcceptedInput;
  private int workingTimeHintQueued;

  private protected SessionBase(SessionRecord record, SessionKind kind, UrdStore store, Func<LlmSelection, LlmModel> getModel,
      ToolCatalog? tools = null, IChatProcesses? processes = null, PendingToolCalls? pending = null,
      PreferenceManager? preferences = null, ModelSelector? modelSelector = null, ISubagentRunner? subagents = null,
      int subagentDepth = 0, ModelBucket? subagentBucket = null) {
    Id = record.Id;
    Kind = kind;
    SubagentDepth = subagentDepth;
    notifications = new SessionNotifications(Id);
    status = new SessionStatus(record.HistoryRevision);
    pauses = store.Pauses.ReadNotices(Id);
    Transcript = new SessionTranscript(Id, store, sessionLock);
    HistoryRevision = record.HistoryRevision;
    snoozedUntil = record.SnoozedUntil;
    WorkingDirectory = record.WorkingDirectory;
    this.store = store;
    this.preferences = preferences ?? new PreferenceManager(store);
    this.modelSelector = modelSelector;
    this.subagentBucket = subagentBucket;
    manager = subagents as SessionManager;
    ToolServices = new(store.Sessions, subagents, subagents as IAgentQuestions);
    inputs = new SessionInputs(this, store, sessionLock, manager?.Questions);
    manualCompaction = new ManualCompaction(this, store, sessionLock);
    Questions = new QuestionDelivery(this, store, sessionLock, manager?.Questions);
    executionController = new SessionExecutionController(this, store, sessionLock, getModel,
        tools ?? new ToolCatalog([]), pending ?? new PendingToolCalls(), manager);
    messageEditing = new MessageEditing(this, store, sessionLock, executionController);
    this.processes = processes;
  }

  private protected async Task<UserImage> SaveImageAsync(Guid imageId, byte[] data, CancellationToken cancellation) {
    using var _ = await sessionLock.AcquireAsync(cancellation);
    ThrowIfClosed();
    return await store.UserImages.SaveAsync(Id, imageId, data, cancellation);
  }

  private protected async Task<DataContent?> ReadImageAsync(Guid imageId, CancellationToken cancellation) {
    using var _ = await sessionLock.AcquireAsync(cancellation);
    ThrowIfClosed();
    return store.UserImages.Read(Id, imageId);
  }

  public Guid Id { get; }
  public SessionTranscript Transcript { get; }
  public string? WorkingDirectory { get; private set; }

  internal SessionKind Kind { get; }
  internal abstract string SelectTitlePrompt(string[] prompts);
  private bool IsPrimary => Kind == SessionKind.Primary;
  internal int SubagentDepth { get; }
  internal bool IsClosed => closed;
  internal ToolSessionServices ToolServices { get; }
  internal QuestionDelivery Questions { get; }
  internal PromptCacheMonitor PromptCache { get; } = new();
  internal SessionExecutionRecorder Recorder => CurrentExecution?.Recorder
      ?? throw new InvalidOperationException("The session has no active execution recorder.");

  internal long HistoryRevision { get; private set; }

  // Caller holds the session lock.
  internal WorkAvailability WorkAvailability => new(
      !closed && acceptingUserMessages && !messageEditing.IsEditing && snoozeCleanup is null, snoozedUntil);
  internal bool IsAcceptingWork => WorkAvailability.IsAvailable;
  // Caller holds the session lock.
  internal WorkAvailability StartAvailability => needsAttention ? default : WorkAvailability;
  internal bool CanStartWork => StartAvailability.IsAvailable;

  internal T DecideInputAdmission<T>(Func<bool, T> decide) => manager is null
      ? decide(true) : manager.Registry.DecideInputAdmission(decide);
  // Caller holds the session lock.
  internal bool CanAcceptEdits => !closed && acceptingUserMessages && !needsAttention && !IsSnoozed
      && snoozeCleanup is null && !IsInterrupted;

  internal void ThrowIfClosed() {
    if (closed)
      throw new KeyNotFoundException($"Session '{Id}' does not exist.");
  }

  private protected async Task<(SessionCloseStatus Status, IReadOnlyList<Guid>? DeletedSessions)> DeleteIfIdleAsync(
      Action ensureManagerOpen, CancellationToken cancellation) {
    using var _ = await sessionLock.AcquireAsync(cancellation);
    ensureManagerOpen();
    cancellation.ThrowIfCancellationRequested();
    if (closed)
      return (SessionCloseStatus.NotFound, null);
    Guid? drainedRun = CurrentExecution is { CanCloseAfterFailure: true } execution ? execution.ExecutionId : null;
    if (messageEditing.IsEditing || (drainedRun is null && (!CanStartWork || CurrentExecution is not null)))
      return (SessionCloseStatus.Busy, null);

    SessionSnapshot snapshot = ReadCurrentSnapshot();
    if (drainedRun is null
        ? snapshot.UnsettledExecutionId is not null || snapshot.AdmissionFenced || snapshot.StopRequested
        : snapshot.UnsettledExecutionId is { } unsettled && unsettled != drainedRun)
      return (SessionCloseStatus.Busy, null);

    // The gate serializes deletion with admission. Only the specific execution that verified
    // cleanup can be deleted without a saved outcome. The store checks the entire tree.
    IReadOnlyList<Guid>? deletedSessions = store.DeletePrimarySessionTree(Id, drainedRun, CancellationToken.None);
    if (deletedSessions is null)
      return (SessionCloseStatus.NotFound, null);

    closed = true;
    manualCompaction.ClearQueueReceipts();
    closeCleanup = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Questions.ForgetRecipient();
    notifications.Close();
    return (SessionCloseStatus.Closed, deletedSessions);
  }

  internal void CompleteCloseCleanup(Exception? failure) {
    if (failure is null)
      closeCleanup!.TrySetResult();
    else {
      closeCleanup!.TrySetException(failure);
      _ = closeCleanup.Task.Exception;
    }
  }

  internal async Task JoinCloseCleanupAsync() {
    Task? pending;
    using (await sessionLock.AcquireAsync())
      pending = closeCleanup?.Task;
    if (pending is not null)
      await pending;
  }

  // Caller holds the session lock.
  internal void ReplaceHistoryRevision(long revision) {
    HistoryRevision = revision;
    InvalidatePromptQueueEntries();
    manualCompaction.Invalidate("Queued compaction skipped because history changed.");
    status.Replaced(revision);
  }

  // Caller holds the session lock.
  private void FenceUserMessages() {
    if (!closed && acceptingUserMessages) {
      acceptingUserMessages = false;
      manualCompaction.Invalidate("Queued compaction cancelled because the session is shutting down.");
      PublishChange();
    }
  }

  // Caller holds the session lock.
  internal SessionExecution? CurrentExecution => executionController.Current;

  // A cold pause or a faulted, fully drained execution is not live work.
  internal SessionExecution? ReadActivityExecution() =>
      !closed && CurrentExecution is { Settlement.IsCompleted: false } execution ? execution : null;
  internal string? ActivityTitle { get; private set; }
  internal void SetActivityTitle(string title) => ActivityTitle = title;

  // Caller holds the session lock.
  internal void MarkAcceptedInput() => hasAcceptedInput = true;

  // Restores the delivered starting view; opening a session alone never composes it.
  internal StartingContext? ReadStartingContext() => store.StartingContexts.Read(Id);
  internal StartingContext? ReadStartingContext(Guid boundaryId) => store.StartingContexts.Read(Id, boundaryId);
  // The selection a session reuses instead of pruning tools and instructions; primaries prune.
  internal virtual StartingContext? ReadInheritedSelection() => null;
  private protected StartingContext? ReadActiveStartingContext(Guid sessionId) => store.StartingContexts.Read(sessionId);
  internal UserPreferences ReadPreferences() => preferences.Read();
  public IReadOnlyList<Guid>? ReadSubagentProviders() => store.Sessions.ReadSubagentProviders(Id);

  internal Task<LlmSelection> ResolveAuxiliaryModelAsync(AuxiliaryModelPurpose purpose,
      UserPreferences captured, CancellationToken cancellation) {
    if (modelSelector is null)
      return Task.FromException<LlmSelection>(new InvalidOperationException("No auxiliary model is configured."));
    return subagentBucket is { } bucket
        ? modelSelector.ResolveAsync(bucket, captured, ReadSubagentProviders(), cancellation)
        : modelSelector.ResolveAsync(purpose, captured, cancellation);
  }

  internal async Task<IReadOnlyList<LlmSelection>> ListCompactionModelsAsync(LlmSelection chatSelection,
      CancellationToken cancellation) {
    IReadOnlyList<Guid>? allowedProviders = ReadSubagentProviders();
    IReadOnlyList<LlmSelection> candidates = modelSelector is null || allowedProviders is { Count: 0 } ? []
        : await modelSelector.ListBucketSelectionsAsync(ModelBucket.Small, ReadPreferences(), allowedProviders, cancellation);
    if (allowedProviders?.Contains(chatSelection.Connection.Id) == false || candidates.Any(candidate =>
        candidate.Connection.Id == chatSelection.Connection.Id && candidate.ModelId == chatSelection.ModelId))
      return candidates;
    return [.. candidates, chatSelection];
  }

  internal Task<bool> CanDelegateAsync(CancellationToken cancellation) =>
      modelSelector is not null && store.Preferences.WithCurrent(p => SubagentDepth < p.MaxSubagentDepth)
          ? modelSelector.HasSubagentProvidersAsync(ReadSubagentProviders(), cancellation)
          : Task.FromResult(false);

  public Task<CompactionReceipt?> CompactAsync(ManualCompactionRequest submission) => manualCompaction.CompactAsync(submission);
  public Task<CompactionReceipt?> CancelQueuedCompactionAsync(Guid operationId) => manualCompaction.CancelQueuedAsync(operationId);
  public Task<CompactionReceipt?> ReadCompactionReceiptAsync(Guid operationId, CancellationToken cancellation = default) =>
      manualCompaction.ReadReceiptAsync(operationId, cancellation);
  public Task<CompactionSummary?> ReadCompactionAsync(Guid id, long revision, CancellationToken cancellation = default) =>
      Transcript.ReadCompactionAsync(id, revision, cancellation);

  // Manager shutdown joins executions before terminating deliberately retained processes.
  internal Task KillProcessesAsync() => processes?.KillAllAsync() ?? Task.CompletedTask;

  public Task<UserMessageReceipt?> ReadUserMessageReceiptAsync(Guid submissionId, CancellationToken cancellation = default) =>
      inputs.ReadUserMessageReceiptAsync(submissionId, cancellation);

  private protected Task<UserMessagePresentation?> ReadPresentationAsync(Guid submissionId, CancellationToken cancellation) =>
      inputs.ReadUserMessagePresentationAsync(submissionId, cancellation);
  public Task<ContinuationReceipt?> ReadContinuationReceiptAsync(Guid operationId, CancellationToken cancellation = default) =>
      inputs.ReadContinuationReceiptAsync(operationId, cancellation);
  public Task<NotSentPage> ReadNotSentInputsAsync(string? cursor = null, CancellationToken cancellation = default) =>
      inputs.ReadNotSentInputsAsync(cursor, cancellation);
  public Task<bool> RemovePendingInputAsync(Guid executionId, Guid submissionId) =>
      inputs.RemovePendingInputAsync(executionId, submissionId);

  public async Task<SessionSnapshot> ReadSnapshotAsync(CancellationToken cancellation = default) {
    using var _ = await sessionLock.AcquireAsync(cancellation);
    return ReadSnapshotLocked();
  }

  private SessionSnapshot ReadSnapshotLocked() {
    SessionSnapshot snapshot = ReadCurrentSnapshot();
    bool locallyIdle = CanStartWork && CurrentExecution is null
        && snapshot.UnsettledExecutionId is null && !snapshot.AdmissionFenced && !snapshot.StopRequested;
    bool canRemovePending = CanStartWork && !snapshot.AdmissionFenced && !snapshot.StopRequested
        && CurrentExecution is { IsStopping: false } && snapshot.UnsettledExecutionId == CurrentExecution.ExecutionId;
    string? compactionReason = CompactionUnavailableReason(snapshot);
    InterruptControl? interrupt = IsInterrupted && snapshot.UnsettledExecutionId is { } executionId
        ? store.Pauses.ReadInterrupt(new(Id, executionId, snapshot.HistoryRevision)) : null;
    inputs.ObservePromptQueueHold();
    return snapshot with {
      PromptQueueVersion = IsPrimary ? inputs.PromptQueueVersion : null,
      StopAction = ReadStopAction(snapshot, interrupt),
      InterruptId = interrupt?.Id,
      PromptQueueInterruptId = inputs.QueueInterruptId,
      PromptQueueResumeOperationId = IsPrimary ? executionController.ReadInterruptibleQueueResume(AllowsInterruption) : null,
      PendingResumeOperationId = interrupt?.PendingResumeOperationId,
      ActiveResumeOperationId = CurrentExecution?.ResumeOperationId,
      RequiresRecovery = needsAttention,
      CanCloseAfterFailure = CurrentExecution?.CanCloseAfterFailure == true,
      IsCompacting = CurrentExecution?.IsCompacting == true,
      QueuedCompactionId = manualCompaction.QueuedId,
      ManualCompactionId = CurrentExecution is { IsManualCompaction: true } manual ? manual.ExecutionId : null,
      CompactionUnavailableReason = compactionReason,
      ContextUsage = SessionStatus.WithLiveContextUsage(snapshot.ContextUsage, snapshot.AdmissionFenced,
          snapshot.StopRequested, CurrentExecution),
      WorkingDirectory = WorkingDirectory,
      CanChangeWorkingDirectory = CanChangeWorkingDirectory(snapshot),
      CanContinue = (snapshot.CanContinue && locallyIdle) || CanResume(snapshot, interrupt),
      CanCompact = compactionReason is null,
      PendingInputs = snapshot.PendingInputs.Select(input => input with {
        CanRemove = input.CanRemove && canRemovePending
      }).ToArray()
    };
  }

  // Only a claimed title can race a rename. Let it settle outside the lock, not the entire turn.
  internal async Task<string> RenameAsync(string title, CancellationToken cancellation = default) {
    if (!IsPrimary)
      throw new InvalidOperationException("Only primary sessions can be renamed.");
    string saved;
    bool snoozed;
    while (true) {
      Task pending;
      using (await sessionLock.AcquireAsync(cancellation)) {
        ThrowIfClosed();
        manager?.Registry.ThrowIfShuttingDown();
        cancellation.ThrowIfCancellationRequested();
        pending = CurrentExecution?.TitleCompletion ?? Task.CompletedTask;
        if (pending.IsCompleted) {
          saved = WriteToStore(() => store.Prepass.RenamePrimary(Id, title));
          SetActivityTitle(saved);
          PublishChange(saved);
          snoozed = IsSnoozed;
          break;
        }
      }
      await pending.WaitAsync(cancellation);
    }
    if (snoozed)
      manager?.NotifySnoozeChanged(Id);
    return saved;
  }

  public async Task<string?> TryChangeWorkingDirectoryAsync(string path) {
    var selection = WorkingDirectorySelection.Open(path);
    using (await sessionLock.AcquireAsync()) {
      ThrowIfClosed();
      SessionSnapshot snapshot = ReadCurrentSnapshot();
      if (!CanChangeWorkingDirectory(snapshot))
        return null;

      string normalized = store.Preferences.WithCurrent(selection.CheckRules);
      WriteToStore(() => store.Sessions.SetWorkingDirectory(Id, normalized));
      WorkingDirectory = normalized;
      PublishChange();
      return normalized;
    }
  }

  public Task<IDisposable> SubscribeAsync(Action<SessionChange> observer, bool watched,
      CancellationToken cancellation = default) => SubscribeAsync(observer, watched, snapshotHints: false, cancellation);

  internal async Task<IDisposable> SubscribeAsync(Action<SessionChange> observer, bool watched, bool snapshotHints,
      CancellationToken cancellation) {
    ArgumentNullException.ThrowIfNull(observer);
    using var _ = await sessionLock.AcquireAsync(cancellation);
    if (closed)
      return notifications.SubscribeClosed(observer);
    var tab = store.Snapshots.ReadTabState(Id);
    string currentStatus = status.Subscribe(tab.HistoryRevision, tab.UnsettledExecutionId, tab.LastOutcome,
        IsAcceptingWork, needsAttention, CurrentExecution, pauses);
    return notifications.Subscribe(observer, watched, currentStatus, tab.Title, HasPendingUserQuestion, pauses, snapshotHints);
  }

  private protected Task<ContinuationReceipt?> AdmitContinuationAsync(ContinuationSubmission submission) =>
      inputs.AdmitContinuationAsync(submission);
  private protected Task<UserMessageReceipt> AdmitUserMessageAsync(UserMessageSubmission submission) =>
      inputs.AdmitUserMessageAsync(submission);

  private protected Task<PromptQueueView> ReadQueuedPromptsAsync(CancellationToken cancellation) =>
      inputs.ReadPromptQueueAsync(cancellation);

  private protected Task<PromptQueueReceipt> EnqueuePromptAsync(UserMessageSubmission submission) =>
      inputs.QueuePromptAsync(submission);

  private protected Task<PromptQueueReceipt?> ReadQueuedPromptReceiptAsync(Guid submissionId, CancellationToken cancellation) =>
      inputs.ReadPromptQueueReceiptAsync(submissionId, cancellation);

  private protected Task RemoveQueuedPromptsAsync(Guid? submissionId) => inputs.ClearPromptQueueAsync(submissionId);

  internal Task OpenPromptQueueAsync() => inputs.OpenPromptQueueAsync();

  // Claim under the session lock. The execution prepares the captured history after unlocking.
  internal ClaimedLlmRequest? CreateNextRequest(SessionExecution execution) {
    inputs.AdmitPromptsBeforeClaim();
    if (execution.IsManualCompaction)
      return null;

    bool hasPendingTools = execution.HasPendingTools;
    if (!CanRecordExecution(execution.Identity))
      return null;

    return inputs.CollectPending(execution.Identity, Guid.NewGuid(), hasPendingTools);
  }

  private protected Task<Guid> AdmitAssignmentAsync(string task, SubagentContextInput? context,
      LlmSelection selection, Guid parentSessionId) => inputs.AdmitAssignmentAsync(task, context, selection, parentSessionId);

  public Task<MessageEditReceipt?> ReadMessageEditReceiptAsync(Guid operationId, CancellationToken cancellation = default) =>
      messageEditing.ReadReceiptAsync(operationId, cancellation);
  private protected Task<MessageEditReceipt> ReplaceUserMessageAsync(MessageEditSubmission submission) =>
      messageEditing.ReplaceAsync(submission);

  internal async Task StopAcceptingUserMessagesAsync() {
    using var _ = await sessionLock.AcquireAsync();
    FenceUserMessages();
  }

  // A failed Stop write must not prevent cancellation or skip joining owned work.
  internal async Task StopExecutionAsync() {
    Task? pendingEdit;
    using (await sessionLock.AcquireAsync())
      pendingEdit = messageEditing.PendingEdit;
    await Task.WhenAll(executionController.StopAndDrainAsync(), MessageEditing.JoinPendingEditAsync(pendingEdit));
  }

  public Task<StopReceipt> RequestStopAsync(Guid executionId, StopAction? expectedAction = null,
      Guid? expectedResumeOperationId = null, Guid? expectedInterruptId = null) {
    if (executionId == Guid.Empty)
      throw new ArgumentException("An execution ID is required.", nameof(executionId));
    if (expectedAction is { } action && !Enum.IsDefined(action))
      throw new ArgumentOutOfRangeException(nameof(expectedAction));
    if (expectedResumeOperationId == Guid.Empty || (expectedResumeOperationId is not null && expectedAction != StopAction.Interrupt))
      throw new ArgumentOutOfRangeException(nameof(expectedResumeOperationId));
    if (expectedInterruptId == Guid.Empty || (expectedInterruptId is not null && expectedAction != StopAction.EndPaused))
      throw new ArgumentOutOfRangeException(nameof(expectedInterruptId));
    return IsPrimary && manager is not null
        ? manager.StopTreeAsync(this, executionId, expectedAction, expectedResumeOperationId, expectedInterruptId)
        : StopLocalAsync(executionId, expectedAction, expectedResumeOperationId, expectedInterruptId);
  }

  private async Task<StopReceipt> StopLocalAsync(Guid executionId, StopAction? expectedAction, Guid? expectedResumeOperationId,
      Guid? expectedInterruptId) {
    using var _ = await sessionLock.AcquireAsync();
    return StopTree(executionId, [this], expectedAction, expectedResumeOperationId, expectedInterruptId);
  }

  internal Task<SubagentRunResult?> RejoinSubagentAsync(ExecutionIdentity parent, RecoveredDelegation call,
      ModelBucket bucket, CancellationToken cancellation) =>
      manager?.RejoinSubagentAsync(parent, SubagentDepth + 1, call, bucket, cancellation)
          ?? throw new InvalidOperationException("This session does not support subagent runs.");

  internal Task<SessionExecutionResult> WaitForExecutionFinishAsync(Guid executionId, CancellationToken cancellation = default) =>
      executionController.WaitForFinishAsync(executionId, cancellation);

  // Caller holds the session lock. Results may finish during Stop, but no new work may start.
  internal bool CanRecordExecution(Guid executionId, bool allowStopping = false) =>
      IsCurrentExecution(executionId) && (allowStopping || (!CurrentExecution!.IsStopping && !CurrentExecution.IsDrainingInterrupt));

  // Captured identities can outlive a history edit; never authorize their writes in a new revision.
  internal bool CanRecordExecution(ExecutionIdentity identity, bool allowStopping = false) =>
      identity.SessionId == Id && identity.HistoryRevision == HistoryRevision
      && CanRecordExecution(identity.ExecutionId, allowStopping);

  // Live tool output is transient and only useful to currently watched sessions.
  internal void PublishToolProgress(ToolProgressUpdate progress) => notifications.PublishToolProgress(progress);

  internal void PublishRowFactsDirty() => notifications.PublishRowFactsDirty();

  internal Lock ToolDraftGate => notifications.ToolDraftGate;
  internal void PublishToolDraft(ToolDraftUpdate draft, Func<ToolDraftUpdate>? readLatest) =>
      notifications.PublishToolDraft(draft, readLatest);

  // Caller holds the session lock. The execution starts only after admission releases it.
  internal TaskCompletionSource StartExecutionAfterUnlock(Guid executionId, LlmSelection selection,
      ManualCompactionRequest? compaction = null, ClaimedLlmRequest? firstRequest = null, string? compactionSkipReason = null,
      bool recovering = false, Guid? resumeOperationId = null) {
    if (compaction is null && !recovering)
      status.ClearResponseWarning();
    return executionController.Register(executionId, selection, compaction, firstRequest, compactionSkipReason, recovering, resumeOperationId);
  }

  // Caller holds the session lock after accepting and saving the model response.
  internal void RecordProviderResponseWarning(ProviderResponseWarning warning) => status.RecordResponseWarning(warning);

  // Caller holds the session lock. Save before releasing resources or publishing settlement.
  internal (SessionExecutionResult Saved, QueuedInputStart? Next) SaveSettlement(Guid executionId,
      ExecutionOutcome outcome, WorkingTimeCheckpoint? checkpoint) {
    var (saved, next) = store.SessionExecutions.TryFinish(Id, executionId, outcome, canStartQueuedInput: CanStartWork, checkpoint);
    if (saved is { Outcome: not ExecutionOutcome.Completed })
      InvalidatePromptQueueEntries();
    return (saved ?? throw new InvalidOperationException("The current execution could not be settled."), next);
  }

  // Caller holds the session lock. A completed run may admit a queued waking ask.
  internal TaskCompletionSource? FinishExecution(SessionExecution execution, SessionExecutionResult saved,
      QueuedInputStart? next, out bool notifyCompletion) {
    bool returning = IsPrimary && saved.Outcome == ExecutionOutcome.Completed && !HasPendingUserQuestion
        && status.ReadCurrent(IsAcceptingWork, needsAttention, CurrentExecution, pauses) is "running" or "waiting" or "compacting";
    Questions.FinishExecution(failedConversation: saved.Outcome == ExecutionOutcome.Failed && !execution.IsManualCompaction);
    executionController.ReleaseExecution(execution);
    notifications.ClearToolDrafts();
    status.Settled(saved);
    if (saved.Outcome != ExecutionOutcome.Completed)
      inputs.RefreshWaitingPrompts();
    if (pauses.Length != 0)
      pauses = store.Pauses.ReadNotices(Id);
    TaskCompletionSource? inputStart = next is null ? null : StartExecutionAfterUnlock(next.ExecutionId, next.Selection);
    if (returning && !HasPendingUserQuestion
        && status.ReadCurrent(IsAcceptingWork, needsAttention, CurrentExecution, pauses) == "idle")
      manager?.ReturnWorkspaceTab(Id);
    PublishChange();
    if (saved.Outcome != ExecutionOutcome.Completed)
      PublishRowFactsDirty();
    TaskCompletionSource? wakeStart = inputStart is null && saved.Outcome == ExecutionOutcome.Completed
        ? Questions.StartPendingQuestionRun() : null;
    // Stop cancels the current execution, not an independently accepted queued compaction.
    TaskCompletionSource? nextStart = inputStart ?? wakeStart ?? manualCompaction.StartQueued();
    if (nextStart is null)
      Questions.FailUndeliveredNonWaking();
    if (saved.Outcome != ExecutionOutcome.Completed)
      completionPending = false;
    else if (!execution.IsManualCompaction)
      completionPending = true;
    notifyCompletion = completionPending && IsPrimary && nextStart is null
        && !HasPendingUserQuestion && CanStartWork;
    if (notifyCompletion)
      completionPending = false;
    return nextStart;
  }

  internal void NotifyCompletion() => manager?.NotifyAttention(AttentionKind.Completion);
  internal void ReportDispatchFailure(DispatchDisposition disposition, Exception failure) {
    try {
      manager?.DispatchFailed?.Invoke(PromptDispatchFailure.Capture(Id, disposition, failure));
    } catch (Exception) {
      // Diagnostic capture and local storage are best effort, even when the observer fails.
    }
  }

  internal Action<Guid, ToolArgumentRejection>? ReportToolRejection => manager?.ReportToolRejection;
  internal Action<OutputRecovery>? ReportOutputRecovery => manager?.ReportOutputRecovery;
  internal TimeProvider BackgroundResultClock => manager?.BackgroundResultClock ?? TimeProvider.System;

  internal void NotifyDiscovery() => manager?.NotifyPrimaryPromoted(Id);

  private bool IsCurrentExecution(Guid executionId) => executionController.IsCurrent(executionId);

  internal async Task<T> ReadUnderLockAsync<T>(Func<T> read, CancellationToken cancellation = default) {
    using var _ = await sessionLock.AcquireAsync(cancellation);
    return read();
  }

  internal async Task<SessionMetrics> ReadMetricsAsync(CancellationToken cancellation) {
    using var _ = await sessionLock.AcquireAsync(cancellation);
    ThrowIfClosed();
    return ProjectMetrics(store.Snapshots.ReadMetrics(Id));
  }

  internal async Task<SessionMetrics> ProjectMetricsAsync(StoredSessionMetrics stored, CancellationToken cancellation) {
    using var _ = await sessionLock.AcquireAsync(cancellation);
    ThrowIfClosed();
    return ProjectMetrics(stored);
  }

  // Caller holds the session lock.
  private SessionMetrics ProjectMetrics(StoredSessionMetrics stored) =>
      status.WithLiveMetrics(stored, IsAcceptingWork, CurrentExecution, pauses.Length != 0);

  // Caller holds the session lock.
  internal SessionSnapshot ReadCurrentSnapshot() =>
      status.WithLiveState(store.Snapshots.ReadPersisted(Id) with { Pauses = PauseNotices }, IsAcceptingWork, CurrentExecution);

  // Caller holds the session lock. Reuse the normal live fence and estimate without reading a full snapshot.
  internal SubagentView? ReadSubagentView() {
    var (view, unsettled, stopping) = store.Snapshots.ReadSubagentView(Id, live: true);
    return view is null ? null : status.WithLiveSubagentView(view, unsettled, stopping, IsAcceptingWork, CurrentExecution);
  }

  // Caller holds the session lock. LastMeasured describes an older context and cannot gate work.
  internal string? CompactionHistoryReason(SessionSnapshot snapshot) {
    if (snapshot.FirstUserPreview is null && !HasAcceptedInput())
      return "There is no history to compact.";
    SessionContextUsage? usage = CurrentExecution is { IsCompacting: false, ContextEstimate.UsedTokens: long tokens }
        ? new(tokens, SessionContextUsageSource.Estimated) : snapshot.ContextUsage;
    return usage is { Source: not SessionContextUsageSource.LastMeasured, UsedTokens: < 256 }
        ? "Context usage is too low to compact." : null;
  }

  internal string? CompactionUnavailableReason(SessionSnapshot? snapshot = null) {
    snapshot ??= ReadCurrentSnapshot();
    if (pauses.Length != 0 || !CanStartWork || snapshot.AdmissionFenced || snapshot.StopRequested || CurrentExecution?.IsStopping == true)
      return "The session cannot accept compaction now.";
    if (manualCompaction.QueuedId is not null || CurrentExecution?.IsManualCompaction == true)
      return "Manual compaction is already pending or running.";
    if (CurrentExecution is null && snapshot.UnsettledExecutionId is not null)
      return "The session has unsettled work.";
    return CompactionHistoryReason(snapshot);
  }

  // Caller holds the session lock.
  internal TaskCompletionSource? StartQueuedCompaction() => manualCompaction.StartQueued();

  // Caller holds the session lock.
  private bool CanChangeWorkingDirectory(SessionSnapshot snapshot) =>
      WorkingDirectory is not null && CanStartWork && CurrentExecution is null
      && snapshot.UnsettledExecutionId is null && !snapshot.AdmissionFenced && !HasAcceptedInput();

  // Caller holds the session lock. Accepted decisions never become eligible again.
  private bool HasAcceptedInput() => hasAcceptedInput ??= store.Sessions.HasAcceptedInput(Id);

  // Read under the session lock alongside the rest of the tab metadata.
  protected virtual bool HasPendingUserQuestion => false;

  // Timing transitions can occur under provider or tool gates. Queue one watched-state hint,
  // shared by a burst of transitions; it owns neither execution work nor storage.
  internal void HintWorkingTimeChanged() {
    if (Interlocked.Exchange(ref workingTimeHintQueued, 1) == 0)
      _ = PublishWorkingTimeHintAsync();
  }

  private async Task PublishWorkingTimeHintAsync() {
    await Task.Delay(100);
    using var _ = await sessionLock.AcquireAsync();
    Interlocked.Exchange(ref workingTimeHintQueued, 0);
    if (!closed && CurrentExecution?.WorkingTime is not null)
      PublishSnapshotHint();
  }

  // Caller holds the session lock.
  internal void InvalidatePromptQueueEntries() => inputs.InvalidatePromptQueueEntries();

  // Caller holds the session lock.
  internal void PublishSnapshotHint() {
    inputs.ObservePromptQueueHold();
    notifications.PublishSnapshotHint();
  }

  // Caller holds the session lock.
  internal void PublishChange(string? publishedTitle = null, bool questionsChanged = false,
      TranscriptTailExtent? tailExtent = null, bool transcriptRemoved = false) {
    inputs.ObservePromptQueueHold();
    notifications.Publish(status.ReadCurrent(IsAcceptingWork, needsAttention, CurrentExecution, pauses), publishedTitle,
        HasPendingUserQuestion, questionsChanged, tailExtent, transcriptRemoved, pauses);
    // Durable prompt dispatch reacts to state changes, not to browser reads.
    if (tailExtent is null)
      inputs.SchedulePromptDispatch();
  }

  // Caller holds the session lock.
  internal void MarkNeedsAttention() {
    if (needsAttention && !acceptingUserMessages)
      return;

    needsAttention = true;
    acceptingUserMessages = false;
    manualCompaction.Invalidate("Queued compaction cancelled because the session needs attention.");
    PublishChange();
  }

  // A failed write may still have been committed, so refuse new user messages rather than guess.
  internal void WriteToStore(Action write) {
    try {
      write();
    } catch (SqliteException) {
      MarkNeedsAttention();
      throw;
    }
  }

  internal T WriteToStore<T>(Func<T> write) {
    try {
      return write();
    } catch (SqliteException) {
      MarkNeedsAttention();
      throw;
    }
  }
}
