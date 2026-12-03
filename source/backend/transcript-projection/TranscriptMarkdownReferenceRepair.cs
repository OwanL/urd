namespace Urd.Core.TranscriptProjection;

// Replace one independently packed settled root. A revision lists repairs in
// descending old order so each range remains valid while applying that batch.
internal sealed record TranscriptMarkdownReferenceRepair(
    int FirstOrder, int OldCount, IReadOnlyList<TranscriptMarkdownBlock> Blocks, IReadOnlyList<int>? OldLayoutOffsets = null) {
  internal int Delta => Blocks.Count - OldCount;
  internal int LayoutDelta => Blocks.Count(block => block.Kind == TranscriptMarkdownBlockKind.Markdown)
      - LayoutCountBefore(OldCount);
  internal int LayoutCountBefore(int offset) => OldLayoutOffsets?.Count(order => order < offset) ?? offset;
}
