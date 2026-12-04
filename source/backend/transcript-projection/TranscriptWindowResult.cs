namespace Urd.Core.TranscriptProjection;

internal abstract record TranscriptWindowResult {
  private TranscriptWindowResult() { }

  internal sealed record Ready(TranscriptBlockWindow Window) : TranscriptWindowResult;
  internal sealed record Deferred : TranscriptWindowResult;
  internal sealed record Unavailable(TranscriptProjectionError Error) : TranscriptWindowResult;
}

internal readonly record struct TranscriptProjectionError(TranscriptProjectionErrorReason Reason, bool Retryable);

internal enum TranscriptProjectionErrorReason {
  BudgetExceeded, BackgroundFormatFailed, Stale, Disposed, FormatFailed
}

// A completion is an edge, not a promise that the requested viewport is readable.
// Consumers subscribe before reading and reconcile against the version on a wake.
internal readonly record struct TranscriptProjectionCompletion(Guid SessionId, long Version);
