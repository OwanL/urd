using Urd.Core.Sessions;

namespace Urd.Core.TranscriptProjection;

// Immutable facts captured in one short durable read transaction.
internal sealed record TranscriptProjectionPlan(TranscriptPositionState State, string? WorkingDirectory,
    IReadOnlyList<TranscriptProjectionEntry> Entries, int Target, TranscriptFoldProjection Projection, TranscriptSourceAnchor? SourceAnchor);

internal sealed record TranscriptProjectionEntry(long Ordinal, long Rank, long SourceBytes, long PrefixWeight,
    long ProjectedWeight, TranscriptEntryDescriptor Entry, TranscriptChildFacts? Child, TranscriptFoldFacts? Fold,
    bool Collapsed = false, IReadOnlyList<string>? PreparationInWork = null, string? QuestionChoice = null);
