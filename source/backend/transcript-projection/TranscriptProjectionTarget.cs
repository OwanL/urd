using Urd.Core.Sessions;

namespace Urd.Core.TranscriptProjection;

// The target is resolved against the same committed fold projection as its window.
internal enum TranscriptProjectionTargetKind { Tail, Anchor, Fraction, Neighbor }

internal sealed record TranscriptProjectionTarget(TranscriptProjectionTargetKind Kind,
    TranscriptSourceAnchor? Anchor = null, double Fraction = 0, int Direction = 0);

// Open executions are explicit and bounded so resolving folds cannot scale with history.
internal sealed record TranscriptFoldOptions(IReadOnlySet<Guid> OpenExecutions) {
  internal const int MaximumOpenExecutions = 128;
}

// Positions use the projected rank and source-weight coordinate space.
internal sealed record TranscriptFoldProjection(TranscriptPositionState State, long WorkVersion,
    TranscriptPosition? Target, TranscriptSourceAnchor? Anchor);
