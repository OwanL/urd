using System.Text.Json.Serialization;
using Urd.Core.Execution;
using Urd.Core.Providers;
using Urd.Core.Tools;

namespace Urd.Core.Sessions;

// Status, title and question availability describe tab metadata. A null status marks a watched update.
public sealed record SessionChange([property: JsonPropertyName("session")] Guid SessionId, long Version,
    string? Status = null, string? Title = null,
    [property: JsonPropertyName("toolProgress")] ToolProgressUpdate? ToolProgress = null,
    [property: JsonPropertyName("toolDraft")] ToolDraftUpdate? ToolDraft = null,
    bool HasPendingUserQuestion = false, long StructureVersion = 0, long QuestionsVersion = 0,
    TranscriptTailExtent? TailExtent = null, long TranscriptRemovalVersion = 0, IReadOnlyList<SessionPause>? Pauses = null,
    long SnapshotVersion = 0, [property: JsonIgnore] bool RowFactsDirty = false);

// Transient output for one running tool call. A null Text clears its displayed progress.
public sealed record ToolProgressUpdate(Guid ExecutionId, Guid RequestId, string CallId, string? Text);

// Bounded committed facts combined with live admission and Stop state by SessionBase.
public sealed record SessionSnapshot(
    Guid SessionId, long HistoryRevision, bool AdmissionFenced, bool CanChangeWorkingDirectory,
    Guid? UnsettledExecutionId, bool StopRequested, SessionExecutionResult? LastSettlement,
    string? FirstUserPreview, IReadOnlyList<PendingInputPreview> PendingInputs,
    LlmSelection? LatestLlmSelection = null, bool IsCompacting = false, SessionWorkingTime? WorkingTime = null,
    SessionContextUsage? ContextUsage = null, string? WorkingDirectory = null, bool CanContinue = false,
    string? Title = null, IReadOnlyList<StartingResourcePruningStatus>? Pruning = null,
    PendingResponse? PendingResponse = null, bool CanCompact = false, Guid? QueuedCompactionId = null,
    string? CompactionUnavailableReason = null, Guid? ManualCompactionId = null, bool RequiresRecovery = false,
    bool CanCloseAfterFailure = false, DateTimeOffset? RateLimitRetryAt = null, Guid? QueuedInputExecutionId = null,
    bool IsWaitingForBackgroundTools = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<SessionPause>? Pauses = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? InterruptId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] BackgroundToolActivity? BackgroundTools = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LlmSelection? QueuedInputLlmSelection = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] StopAction? StopAction = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ProviderResponseWarning? ProviderResponseWarning = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? PendingResumeOperationId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ActiveResumeOperationId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? PromptQueueInterruptId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? PromptQueueResumeOperationId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? PromptQueueVersion = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ActivityPhase? AuxiliaryWait = null);

public sealed record StartingResourcePruningStatus(
    string Category, string State, int Total, int Retained, string? Error = null);

public sealed record SessionContextUsage(long UsedTokens, SessionContextUsageSource Source);

public enum SessionContextUsageSource { Measured, Estimated, LastMeasured }

// A bounded preview of an accepted input whose containing request has not started sending.
// Claimed inputs are assigned to a request, but are not yet recorded as attempted.
public sealed record PendingInputPreview(Guid SubmissionId, string Preview, bool CanRemove, bool IsClaimed,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool IsDurable = false);
