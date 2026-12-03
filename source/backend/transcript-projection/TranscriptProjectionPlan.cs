using Urd.Core.Sessions;

namespace Urd.Core.TranscriptProjection;

// Immutable facts captured in one short durable read transaction.
internal sealed record TranscriptProjectionPlan(TranscriptPositionState State, string? WorkingDirectory,
    IReadOnlyList<TranscriptProjectionEntry> Entries, int Target, TranscriptFoldProjection Projection);

internal sealed record TranscriptProjectionEntry(long Ordinal, long Rank, long Weight, long PrefixWeight,
    long ProjectedWeight, TranscriptEntryDescriptor Entry, TranscriptChildFacts? Child, TranscriptFoldFacts? Fold,
    bool Collapsed = false);

internal readonly record struct TranscriptProjectionNotice(Guid SessionId, long Revision, bool Invalidate, bool Closed = false);
