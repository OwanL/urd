using Urd.Core.Context;
using Urd.Core.Execution;

namespace Urd.Core.Sessions;

// Projects guarded session state without owning admission or execution decisions.
internal sealed class SessionStatus(long historyRevision) {
  private bool hasUnownedExecution;
  private bool historyRevisionChanged;
  private SessionExecutionResult? lastSettlement;

  internal void Update(SessionSnapshot stored, SessionExecutionDriver? execution) {
    hasUnownedExecution = stored.UnsettledExecutionId is { } executionId && execution?.ExecutionId != executionId;
    historyRevisionChanged = stored.HistoryRevision != historyRevision;
    lastSettlement = stored.LastSettlement;
  }

  internal void Replaced(long revision) {
    historyRevision = revision;
    historyRevisionChanged = false;
    hasUnownedExecution = false;
    lastSettlement = null;
  }

  internal void Settled(SessionExecutionResult saved) {
    hasUnownedExecution = false;
    lastSettlement = saved;
  }

  internal SessionSnapshot WithLiveState(SessionSnapshot stored, bool acceptingUserMessages, SessionExecutionDriver? execution) {
    var (ownsExecution, fenced, stopping) = LiveState(stored.UnsettledExecutionId, stored.HistoryRevision,
        stored.StopRequested, acceptingUserMessages, execution, stored.Pauses?.Count > 0);
    bool waitingForBackgroundTools = ownsExecution && execution!.IsWaitingForBackgroundTools;
    return stored with {
      AdmissionFenced = fenced,
      StopRequested = stopping,
      WorkingTime = ReadWorkingTime(stored.WorkingTime, ownsExecution ? execution : null),
      RateLimitRetryAt = ownsExecution && !fenced && !stopping ? execution!.RateLimitRetryAt : null,
      IsWaitingForBackgroundTools = waitingForBackgroundTools,
      BackgroundTools = waitingForBackgroundTools && !stopping ? execution!.ReadBackgroundTools() : null
    };
  }

  internal SessionMetrics WithLiveMetrics(StoredSessionMetrics stored, bool acceptingUserMessages,
      SessionExecutionDriver? execution, bool paused) {
    var (ownsExecution, fenced, stopping) = LiveState(stored.UnsettledExecutionId, stored.HistoryRevision,
        stored.StopRequested, acceptingUserMessages, execution, paused);
    SessionMetricsTime time = ownsExecution && execution!.WorkingTime is { } timing
        ? timing.OverlayMetrics(stored.WorkingTime) : stored.WorkingTime;
    SessionContextUsage? context = !fenced && !stopping
        && execution is { IsCompacting: false, ContextEstimate.UsedTokens: long tokens }
        ? new(tokens, SessionContextUsageSource.Estimated) : stored.ContextUsage;
    return new(fenced, time, context, stored.ContextWindow);
  }

  private (bool OwnsExecution, bool Fenced, bool Stopping) LiveState(Guid? unsettledExecutionId, long revision,
      bool stopRequested, bool acceptingUserMessages, SessionExecutionDriver? execution, bool paused) {
    bool ownsExecution = unsettledExecutionId is { } executionId && execution?.ExecutionId == executionId;
    bool fenced = !acceptingUserMessages || revision != historyRevision
        || (unsettledExecutionId is not null && !ownsExecution && !paused);
    return (ownsExecution, fenced, stopRequested || (ownsExecution && execution!.IsStopping));
  }

  private static SessionWorkingTime? ReadWorkingTime(SessionWorkingTime? stored, SessionExecutionDriver? owner) {
    if (owner?.WorkingTime is { } timing)
      return timing.Overlay(stored);
    // The durable lifecycle anchor is not evidence of a live working interval.
    return stored is { StartedAt: not null } ? stored with { StartedAt = null } : stored;
  }

  internal string CurrentStatus(SessionSnapshot stored, bool acceptingUserMessages, bool needsAttention, SessionExecutionDriver? execution) {
    SessionSnapshot snapshot = WithLiveState(stored, acceptingUserMessages, execution);
    return Read(needsAttention, snapshot.AdmissionFenced, execution, snapshot.LastSettlement?.Outcome, snapshot.Pauses);
  }

  internal string ReadCurrent(bool acceptingUserMessages, bool needsAttention, SessionExecutionDriver? execution,
      IReadOnlyList<SessionPause> pauses) =>
      Read(needsAttention, !acceptingUserMessages || (hasUnownedExecution && execution is null && pauses.Count == 0)
          || historyRevisionChanged, execution, lastSettlement?.Outcome, pauses);

  private static string Read(bool needsAttention, bool admissionFenced, SessionExecutionDriver? execution, ExecutionOutcome? lastOutcome,
      IReadOnlyList<SessionPause>? pauses) {
    if (needsAttention)
      return execution?.CanCloseAfterFailure == true ? "faulted-can-close" : "needs-attention";
    if (admissionFenced)
      return "fenced";
    if (pauses is { Count: > 0 } && execution?.IsStopping != true)
      return "paused";
    if (execution is not null) {
      if (execution.IsCompacting)
        return "compacting";
      return execution.IsWaitingForBackgroundTools ? "waiting" : "running";
    }
    return lastOutcome == ExecutionOutcome.Failed ? "failed" : "idle";
  }
}
