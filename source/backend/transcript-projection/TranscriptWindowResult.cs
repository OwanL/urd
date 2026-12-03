namespace Urd.Core.TranscriptProjection;

internal abstract record TranscriptWindowResult {
  private TranscriptWindowResult() { }

  internal sealed record Ready(TranscriptBlockWindow Window) : TranscriptWindowResult;
  internal sealed record Deferred(TranscriptExactKey Key) : TranscriptWindowResult;
  internal sealed record Unavailable(TranscriptExactKey Key, TranscriptProjectionError Error) : TranscriptWindowResult;
}

internal readonly record struct TranscriptProjectionError(TranscriptProjectionErrorReason Reason, bool Retryable);

internal enum TranscriptProjectionErrorReason {
  BudgetExceeded, WorkerUnavailable, WorkerFailed, CacheUnavailable, Stale, Disposed,
  SupportUnavailable, SupportBudgetExceeded, FormatFailed
}

// A notification is an edge, not a promise that a viewport is now readable.
// Guid.Empty identifies a cache turn, not a job completion. Consumers subscribe
// before reading and reconcile against the level on a wake.
internal readonly record struct TranscriptExactCompletion(Guid SessionId, long Version);
