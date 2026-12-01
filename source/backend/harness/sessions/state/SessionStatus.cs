using Urd.Core.Context;
using Urd.Core.Execution;

namespace Urd.Core.Sessions;

// Projects guarded session state without owning admission or execution decisions.
internal sealed class SessionStatus(long historyRevision, SessionKind kind) {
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
    bool ownsExecution = stored.UnsettledExecutionId is { } executionId && execution?.ExecutionId == executionId;
    bool fenced = !acceptingUserMessages || stored.HistoryRevision != historyRevision
        || (stored.UnsettledExecutionId is not null && !ownsExecution && stored.Pauses is not { Count: > 0 });
    bool stopping = stored.StopRequested || (ownsExecution && execution!.IsStopping);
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

  private SessionWorkingTime? ReadWorkingTime(SessionWorkingTime? stored, SessionExecutionDriver? owner) {
    if (owner?.WorkingTime is { } timing)
      return timing.Overlay(stored);
    // The durable lifecycle anchor is not evidence of a live primary interval.
    return kind == SessionKind.Primary && stored is { StartedAt: not null } ? stored with { StartedAt = null } : stored;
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
