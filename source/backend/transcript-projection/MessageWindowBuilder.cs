namespace Urd.Core.TranscriptProjection;

// Captures a bounded projection from a forward formatter iterator without retaining its prefix.
internal sealed class MessageWindowBuilder(int? offset, int limit, bool layoutOnly = false) {
  private readonly Queue<TranscriptMessageBlock> blocks = new();
  private int closestStart = -1;
  private int lastOrder = -1;
  private int nextLayoutOrder;
  private int lastSeenOrder = -1;
  internal int NextLayoutOrder => nextLayoutOrder;
  private bool hasAfter;
  private bool missedReferenceCoverage;
  private bool missedReferenceAnchor;
  private int? provisionalFirstOrder;
  private (TranscriptMessageBlock[] Blocks, int ClosestStart, int LastOrder, bool HasAfter, int NextLayout, int LastSeen)? beforeParagraph;

  internal void BeginRevision(TranscriptMarkdownTailRevision update, Func<TranscriptMarkdownBlock, TranscriptMessageBlock>? encode = null) {
    if (update.ReferenceRepairs is { } repairs)
      foreach (var repair in repairs) Apply(repair, encode);
    if (update.ReplacingSettledFrom is not null && beforeParagraph is { } previous) {
      blocks.Clear();
      foreach (var block in previous.Blocks) blocks.Enqueue(block);
      (closestStart, lastOrder, hasAfter, nextLayoutOrder, lastSeenOrder) =
          (previous.ClosestStart, previous.LastOrder, previous.HasAfter, previous.NextLayout, previous.LastSeen);
    }
    if (provisionalFirstOrder != update.ProvisionalParagraphFirstOrder) beforeParagraph = null;
    provisionalFirstOrder = update.ProvisionalParagraphFirstOrder;
  }

  internal bool HasReferenceGap => missedReferenceAnchor || (missedReferenceCoverage && blocks.Count < limit);

  void Apply(TranscriptMarkdownReferenceRepair repair, Func<TranscriptMarkdownBlock, TranscriptMessageBlock>? encode) {
    if (beforeParagraph is { } earlier) {
      // The structural checkpoint is later than an independently packed root.
      // Revise its saved viewport too, or a later setext flip could resurrect it.
      var snapshot = new MessageWindowBuilder(offset, limit, layoutOnly) {
        closestStart = earlier.ClosestStart, lastOrder = earlier.LastOrder, hasAfter = earlier.HasAfter,
        nextLayoutOrder = earlier.NextLayout, lastSeenOrder = earlier.LastSeen
      };
      foreach (var block in earlier.Blocks) snapshot.blocks.Enqueue(block);
      snapshot.Apply(repair, encode);
      beforeParagraph = (snapshot.blocks.ToArray(), snapshot.closestStart, snapshot.lastOrder, snapshot.hasAfter,
          snapshot.nextLayoutOrder, snapshot.lastSeenOrder);
      missedReferenceCoverage |= snapshot.missedReferenceCoverage;
      missedReferenceAnchor |= snapshot.missedReferenceAnchor;
    }
    if (provisionalFirstOrder is int checkpoint) provisionalFirstOrder = ShiftOrder(checkpoint, repair);
    if (layoutOnly) {
      ApplyLayoutRepair(repair, encode);
      return;
    }
    if (!blocks.TryPeek(out var first) || lastOrder < repair.FirstOrder
        || (repair.Delta == 0 && first.Block.Order >= repair.FirstOrder + repair.OldCount)) return;
    var previous = blocks.ToArray();
    var revised = Replace(previous, repair, encode);
    if (previous[0].Block.Order >= repair.FirstOrder + repair.OldCount || previous[^1].Block.Order < repair.FirstOrder) {
      blocks.Clear();
      foreach (var block in revised) blocks.Enqueue(block);
      lastOrder = ShiftOrder(lastOrder, repair);
      return;
    }

    bool knownAfter = hasAfter;
    bool omittedBefore = previous[0].Block.Order > 0;
    blocks.Clear();
    closestStart = lastOrder = -1;
    hasAfter = false;
    foreach (var block in revised) Add(block);
    hasAfter |= knownAfter;
    missedReferenceCoverage |= offset is null ? omittedBefore : knownAfter;
    missedReferenceAnchor |= offset is not null && omittedBefore && closestStart < 0;
  }

  private void ApplyLayoutRepair(TranscriptMarkdownReferenceRepair repair,
      Func<TranscriptMarkdownBlock, TranscriptMessageBlock>? encode) {
    if (lastSeenOrder < repair.FirstOrder) return;
    int end = repair.FirstOrder + repair.OldCount;
    int layoutCount = checked(nextLayoutOrder + repair.LayoutDelta);
    int seen = lastSeenOrder >= end ? ShiftOrder(lastSeenOrder, repair)
        : checked(repair.FirstOrder + repair.Blocks.Count - 1);
    if (!blocks.TryPeek(out var first) || lastOrder < repair.FirstOrder) {
      nextLayoutOrder = layoutCount;
      lastSeenOrder = seen;
      return;
    }
    var previous = blocks.ToArray();
    blocks.Clear();
    var suffix = previous.Where(block => block.Block.Order >= end).Select(block =>
        block.Rerank(ShiftOrder(block.Block.Order, repair)) with { LayoutOrder = block.LayoutOrder + repair.LayoutDelta });
    if (first.Block.Order >= end) {
      foreach (var block in suffix) blocks.Enqueue(block);
      lastOrder = ShiftOrder(lastOrder, repair);
    } else {
      int oldRank = first.LayoutOrder!.Value;
      int next = oldRank - repair.LayoutCountBefore(Math.Max(0, first.Block.Order - repair.FirstOrder));
      var prefix = previous.TakeWhile(block => block.Block.Order < repair.FirstOrder).ToArray();
      if (prefix.Length != 0) next = prefix[^1].LayoutOrder!.Value + 1;
      bool knownAfter = hasAfter && lastSeenOrder >= end;
      bool omittedBefore = oldRank > 0;
      closestStart = lastOrder = -1;
      hasAfter = false;
      foreach (var block in prefix) Add(block);
      nextLayoutOrder = next;
      foreach (var raw in repair.Blocks) Add(encode?.Invoke(raw) ?? new(raw, 0));
      foreach (var block in suffix) Add(block);
      hasAfter |= knownAfter;
      missedReferenceCoverage |= offset is null ? omittedBefore : knownAfter;
      missedReferenceAnchor |= offset is not null && omittedBefore && closestStart < 0;
    }
    nextLayoutOrder = layoutCount;
    lastSeenOrder = seen;
  }

  static TranscriptMessageBlock[] Replace(TranscriptMessageBlock[] previous, TranscriptMarkdownReferenceRepair repair,
      Func<TranscriptMarkdownBlock, TranscriptMessageBlock>? encode) {
    if (previous.Length == 0 || previous[^1].Block.Order < repair.FirstOrder) return previous;
    int end = repair.FirstOrder + repair.OldCount;
    var suffix = previous.Where(block => block.Block.Order >= end).Select(block => block.Rerank(ShiftOrder(block.Block.Order, repair)));
    return previous[0].Block.Order >= end ? suffix.ToArray()
        : [.. previous.TakeWhile(block => block.Block.Order < repair.FirstOrder),
           .. repair.Blocks.Select(block => encode?.Invoke(block) ?? new TranscriptMessageBlock(block, 0)), .. suffix];
  }

  static int ShiftOrder(int order, TranscriptMarkdownReferenceRepair repair) =>
      order >= repair.FirstOrder + repair.OldCount ? checked(order + repair.Delta) : order;

  internal void Add(TranscriptMessageBlock block) {
    if (block.Block.Order == provisionalFirstOrder)
      beforeParagraph = (blocks.ToArray(), closestStart, lastOrder, hasAfter, nextLayoutOrder, lastSeenOrder);
    if (layoutOnly) {
      lastSeenOrder = block.Block.Order;
      if (block.Block.Kind != TranscriptMarkdownBlockKind.Markdown) return;
      block = block with { LayoutOrder = block.LayoutOrder ?? nextLayoutOrder };
      nextLayoutOrder = checked(block.LayoutOrder.Value + 1);
    }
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
    lastOrder = block.Block.Order;
  }

  // An emitted lookahead block proves the after edge. The settled source
  // boundary proves that a later block cannot replace the selected anchor.
  // The window must also end before any still-provisional layout (even when
  // the selected anchor itself is before that layout).
  internal bool CanStopAt(int settledThrough, int? provisionalFirstOrder) =>
      !HasReferenceGap && offset is int target && target < settledThrough && hasAfter
      && (provisionalFirstOrder is not int first || lastOrder < first);

  internal TranscriptMessagePage Finish() => new(blocks.ToArray(),
      blocks.TryPeek(out var first) && (layoutOnly ? first.LayoutOrder : first.Block.Order) > 0, hasAfter);
}
