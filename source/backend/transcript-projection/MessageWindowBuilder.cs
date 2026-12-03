namespace Urd.Core.TranscriptProjection;

// Captures a bounded projection from a forward formatter iterator without retaining its prefix.
internal sealed class MessageWindowBuilder(int? offset, int limit) {
  private readonly Queue<TranscriptMessageBlock> blocks = new();
  private int closestStart = -1;
  private int lastOrder = -1;
  private bool hasAfter;
  private int? provisionalFirstOrder;
  private (TranscriptMessageBlock[] Blocks, int ClosestStart, int LastOrder, bool HasAfter)? beforeParagraph;

  internal void BeginRevision(TranscriptMarkdownTailRevision update) {
    if (update.ReplacingSettledFrom is not null && beforeParagraph is { } previous) {
      blocks.Clear();
      foreach (var block in previous.Blocks) blocks.Enqueue(block);
      (closestStart, lastOrder, hasAfter) = (previous.ClosestStart, previous.LastOrder, previous.HasAfter);
    }
    if (provisionalFirstOrder != update.ProvisionalParagraphFirstOrder) beforeParagraph = null;
    provisionalFirstOrder = update.ProvisionalParagraphFirstOrder;
  }

  internal void Add(TranscriptMessageBlock block) {
    if (block.Block.Order == provisionalFirstOrder)
      beforeParagraph = (blocks.ToArray(), closestStart, lastOrder, hasAfter);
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
    if (blocks.Count < limit) {
      blocks.Enqueue(block);
      lastOrder = block.Block.Order;
    } else {
      hasAfter = true;
    }
  }

  internal void Apply(TranscriptMarkdownListLayout layout) {
    for (var remaining = blocks.Count; remaining > 0; remaining--)
      blocks.Enqueue(blocks.Dequeue().Apply(layout));
  }

  private void KeepNewest(TranscriptMessageBlock block) {
    if (blocks.Count == limit)
      blocks.Dequeue();
    blocks.Enqueue(block);
  }

  // An emitted lookahead block proves the after edge. The settled source
  // boundary proves that a later block cannot replace the selected anchor.
  // The window must also end before any still-provisional layout (even when
  // the selected anchor itself is before that layout).
  internal bool CanStopAt(int settledThrough, int? provisionalFirstOrder) =>
      offset is int target && target < settledThrough && hasAfter
      && (provisionalFirstOrder is not int first || lastOrder < first);

  internal TranscriptMessagePage Finish() => new(blocks.ToArray(),
      blocks.TryPeek(out var first) && first.Block.Order > 0, hasAfter);
}
