using Urd.Core.Context;
using Urd.Core.Execution;
using Urd.Core.Providers;

namespace Urd.Core.Sessions;

// Projects guarded session state without owning admission or execution decisions.
internal sealed class SessionStatus(long historyRevision) {
  private bool hasUnownedExecution;
  private bool historyRevisionChanged;
  private ExecutionOutcome? lastOutcome;
  private ProviderResponseWarning? responseWarning;

  // Keep one finding through tool follow-ups, until the next conversation turn.
  internal void RecordResponseWarning(ProviderResponseWarning warning) => responseWarning ??= warning;
  internal void ClearResponseWarning() => responseWarning = null;

  internal void Update(SessionSnapshot stored, SessionExecution? execution) =>
      Update(stored.HistoryRevision, stored.UnsettledExecutionId, stored.LastSettlement?.Outcome, execution);

  private void Update(long revision, Guid? unsettled, ExecutionOutcome? outcome, SessionExecution? execution) {
    hasUnownedExecution = unsettled is { } executionId && execution?.ExecutionId != executionId;
    historyRevisionChanged = revision != historyRevision;
    lastOutcome = outcome;
  }

  internal void Replaced(long revision) {
    historyRevision = revision;
    historyRevisionChanged = false;
    hasUnownedExecution = false;
    lastOutcome = null;
    ClearResponseWarning();
  }

  internal void Settled(SessionExecutionResult saved) {
    hasUnownedExecution = false;
    lastOutcome = saved.Outcome;
  }

  internal SessionSnapshot WithLiveState(SessionSnapshot stored, bool acceptingUserMessages, SessionExecution? execution) {
    var (ownsExecution, fenced, stopping) = LiveState(stored.UnsettledExecutionId, stored.HistoryRevision,
        stored.StopRequested, acceptingUserMessages, execution, stored.Pauses?.Count > 0);
    bool waitingForBackgroundTools = ownsExecution && execution!.IsWaitingForBackgroundTools;
    return stored with {
      AdmissionFenced = fenced,
      StopRequested = stopping,
      WorkingTime = ReadWorkingTime(stored.WorkingTime, ownsExecution ? execution : null),
      AuxiliaryWait = ownsExecution && !fenced && !stopping ? execution!.AuxiliaryWait : null,
      RateLimitRetryAt = ownsExecution && !fenced && !stopping ? execution!.RateLimitRetryAt : null,
      IsWaitingForBackgroundTools = waitingForBackgroundTools,
      BackgroundTools = waitingForBackgroundTools && !stopping ? execution!.ReadBackgroundTools() : null,
      ProviderResponseWarning = stored.HistoryRevision == historyRevision ? responseWarning : null
    };
  }

  internal SubagentView WithLiveSubagentView(SubagentView stored, Guid? unsettledExecutionId, bool stopRequested,
      bool acceptingUserMessages, SessionExecution? execution) {
    var (ownsExecution, fenced, stopping) = LiveState(unsettledExecutionId, stored.HistoryRevision,
        stopRequested, acceptingUserMessages, execution, paused: false);
    return stored with {
      AdmissionFenced = fenced,
      WorkingTime = ReadWorkingTime(stored.WorkingTime, ownsExecution ? execution : null),
      ContextUsage = WithLiveContextUsage(stored.ContextUsage, fenced, stopping, execution)
    };
  }

  internal SessionMetrics WithLiveMetrics(StoredSessionMetrics stored, bool acceptingUserMessages,
      SessionExecution? execution, bool paused) {
    var (ownsExecution, fenced, stopping) = LiveState(stored.UnsettledExecutionId, stored.HistoryRevision,
        stored.StopRequested, acceptingUserMessages, execution, paused);
    SessionMetricsTime time = ownsExecution && execution!.WorkingTime is { } timing
        ? timing.OverlayMetrics(stored.WorkingTime) : stored.WorkingTime;
    SessionContextUsage? context = WithLiveContextUsage(stored.ContextUsage, fenced, stopping, execution);
    return new(fenced, time, context, stored.ContextWindow);
  }

  internal static SessionContextUsage? WithLiveContextUsage(SessionContextUsage? stored, bool fenced, bool stopping,
      SessionExecution? execution) => !fenced && !stopping
          && execution is { IsCompacting: false, ContextEstimate.UsedTokens: long tokens }
      ? new(tokens, SessionContextUsageSource.Estimated) : stored;

  private (bool OwnsExecution, bool Fenced, bool Stopping) LiveState(Guid? unsettledExecutionId, long revision,
      bool stopRequested, bool acceptingUserMessages, SessionExecution? execution, bool paused) {
    bool ownsExecution = unsettledExecutionId is { } executionId && execution?.ExecutionId == executionId;
    bool fenced = !acceptingUserMessages || revision != historyRevision
        || (unsettledExecutionId is not null && !ownsExecution && !paused);
    return (ownsExecution, fenced, stopRequested || (ownsExecution && execution!.IsStopping));
  }

  private static SessionWorkingTime? ReadWorkingTime(SessionWorkingTime? stored, SessionExecution? owner) {
    if (owner?.WorkingTime is { } timing)
      return timing.Overlay(stored);
    // The durable lifecycle anchor is not evidence of a live working interval.
    return stored is { StartedAt: not null } ? stored with { StartedAt = null } : stored;
  }

  internal string Subscribe(long revision, Guid? unsettled, ExecutionOutcome? outcome, bool acceptingUserMessages,
      bool needsAttention, SessionExecution? execution, IReadOnlyList<SessionPause> pauses) {
    Update(revision, unsettled, outcome, execution);
    bool fenced = !acceptingUserMessages || historyRevisionChanged || (hasUnownedExecution && pauses.Count == 0);
    return Read(needsAttention, fenced, execution, lastOutcome, pauses);
  }

  internal string ReadCurrent(bool acceptingUserMessages, bool needsAttention, SessionExecution? execution,
      IReadOnlyList<SessionPause> pauses) =>
      Read(needsAttention, !acceptingUserMessages || (hasUnownedExecution && execution is null && pauses.Count == 0)
          || historyRevisionChanged, execution, lastOutcome, pauses);

  private static string Read(bool needsAttention, bool admissionFenced, SessionExecution? execution, ExecutionOutcome? lastOutcome,
      IReadOnlyList<SessionPause>? pauses) {
    if (needsAttention)
      return execution?.CanCloseAfterFailure == true ? "faulted-can-close" : "needs-attention";
    if (admissionFenced)
      return "fenced";
    if (pauses is { Count: > 0 } && (execution?.IsStopping != true || pauses.Any(pause => pause.Reason == PauseReason.Interrupted)))
      return "paused";
    if (execution is not null) {
      if (execution.IsCompacting)
        return "compacting";
      return execution.IsWaitingForBackgroundTools ? "waiting" : "running";
    }
    return lastOutcome == ExecutionOutcome.Failed ? "failed" : "idle";
  }
}
