namespace Urd.Core.TranscriptProjection;

// Captures a bounded window from a forward whole-message formatter iterator.
internal sealed class MessageWindowBuilder(int? offset, int limit, int before = 0) {
  private readonly Queue<TranscriptMessageBlock> blocks = new();
  private int closestStart = -1;
  private bool hasAfter;

  internal void Add(TranscriptMessageBlock block) {
    if (offset is null) {
      if (blocks.Count == limit)
        blocks.Dequeue();
      blocks.Enqueue(block);
      return;
    }

    int start = block.Block.Source.Start;
    if (start <= offset.Value && start >= closestStart) {
      // Match the manifest seek: nearest source start, then highest order at equal starts.
      closestStart = start;
      hasAfter = false;
      blocks.Enqueue(block);
      while (blocks.Count > before + 1)
        blocks.Dequeue();
      return;
    }
    if (blocks.Count < limit)
      blocks.Enqueue(block);
    else
      hasAfter = true;
  }

  internal TranscriptMessagePage Finish() => new(blocks.ToArray(),
      blocks.TryPeek(out var first) && first.Block.Order > 0, hasAfter);
}
