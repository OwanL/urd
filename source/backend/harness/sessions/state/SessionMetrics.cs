namespace Urd.Core.Sessions;

// Working-menu projection. Time is an anchor, not a per-second server update.
internal sealed record SessionMetrics(bool AdmissionFenced, SessionMetricsTime WorkingTime,
    SessionContextUsage? ContextUsage, int? ContextWindow);

internal readonly record struct SessionMetricsTime(long CompletedMilliseconds, DateTimeOffset? StartedAt, bool HasUnknownDuration);

internal sealed record StoredSessionMetrics(long HistoryRevision, Guid? UnsettledExecutionId, bool StopRequested,
    SessionMetricsTime WorkingTime, SessionContextUsage? ContextUsage, int? ContextWindow);
