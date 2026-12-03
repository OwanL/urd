namespace Urd.Core.TranscriptProjection;

#pragma warning disable S3871 // Converted to a typed window result inside the projection reader.
internal sealed class TranscriptSupportException(TranscriptProjectionError error, bool cacheBusy = false) : Exception {
  internal TranscriptProjectionError Error { get; } = error;
  internal bool CacheBusy { get; } = cacheBusy;

  internal static TranscriptSupportException Unavailable(bool cacheBusy = false) =>
      new(new(TranscriptProjectionErrorReason.SupportUnavailable, true), cacheBusy);
  internal static TranscriptSupportException Budget() => new(new(TranscriptProjectionErrorReason.SupportBudgetExceeded, false));
}
#pragma warning restore S3871
