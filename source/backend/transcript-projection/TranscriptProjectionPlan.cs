using Urd.Core.Sessions;

namespace Urd.Core.TranscriptProjection;

// Immutable facts captured in one short durable read transaction.
internal sealed record TranscriptProjectionPlan(TranscriptPositionState State, string? WorkingDirectory,
    IReadOnlyList<TranscriptProjectionEntry> Entries, int Target);

internal sealed record TranscriptProjectionEntry(long Ordinal, long Rank, long Weight, TranscriptEntryDescriptor Entry,
    TranscriptChildFacts? Child, TranscriptFoldFacts? Fold);

internal readonly record struct TranscriptProjectionNotice(Guid SessionId, long Revision, bool Invalidate, bool Closed = false);

internal sealed record TranscriptWarmState(long Version, Dictionary<TranscriptEntryRef, TranscriptTextFacts> Entries,
    TranscriptEntryRef? OpenEntry);
