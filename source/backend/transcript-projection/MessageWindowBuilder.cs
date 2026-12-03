namespace Urd.Core.TranscriptProjection;

// Captures a bounded projection from a forward formatter iterator without retaining its prefix.
internal sealed class MessageWindowBuilder(int? offset, int limit) {
  private readonly Queue<TranscriptMessageBlock> blocks = new();
  private int closestStart = -1;
  private bool hasAfter;

  internal void Add(TranscriptMessageBlock block) {
    if (offset is null) {
      KeepNewest(block);
      return;
    }
    int start = block.Block.Source.Start;
    if (block.Block.Kind == TranscriptMarkdownBlockKind.Markdown && start <= offset.Value && start >= closestStart) {
      // Match the manifest seek: nearest layout start, then highest order at equal starts.
      closestStart = start;
      hasAfter = false;
      blocks.Clear();
    }
    if (blocks.Count < limit)
      blocks.Enqueue(block);
    else
      hasAfter = true;
  }

  private void KeepNewest(TranscriptMessageBlock block) {
    if (blocks.Count == limit)
      blocks.Dequeue();
    blocks.Enqueue(block);
  }

  // An emitted lookahead block proves the after edge. The settled source
  // boundary proves that a later block cannot replace the selected anchor.
  internal bool CanStopAt(int settledThrough) => offset is int target && target < settledThrough && hasAfter;

  internal TranscriptMessagePage Finish() => new(blocks.ToArray(),
      blocks.TryPeek(out var first) && first.Block.Order > 0, hasAfter);
}
