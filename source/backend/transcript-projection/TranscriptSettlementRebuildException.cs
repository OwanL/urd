namespace Urd.Core.TranscriptProjection;

// Internal handoff, not a transcript read failure. Replay the exact committed
// extent in the exceptional/background lane when the bounded proof runs out.
#pragma warning disable S3871 // This handoff never escapes the internal transcript formatter.
internal sealed class TranscriptSettlementRebuildException : Exception;
#pragma warning restore S3871
