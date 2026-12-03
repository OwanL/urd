namespace Urd.Core.TranscriptProjection;

// Replace one independently packed settled root. A revision lists repairs in
// descending old order so each range remains valid while applying that batch.
internal sealed record TranscriptMarkdownReferenceRepair(
    int FirstOrder, int OldCount, IReadOnlyList<TranscriptMarkdownBlock> Blocks) {
  internal int Delta => Blocks.Count - OldCount;
}
