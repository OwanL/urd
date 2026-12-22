namespace Urd.Core.TranscriptProjection;

// The formatter and the in-memory index use the same source seek. Keep only
// the selected band; compressed bodies outside it never need decoding.
internal sealed class MessageWindowBuilder<T>(TranscriptMessageSeek seek) {
  private readonly Queue<(int Order, T Value)> blocks = new();
  private int closestStart = -1;
  private bool hasAfter;

  internal void Add(int order, int start, T value) {
    if (seek.Offset is null) {
      if (blocks.Count == seek.Limit)
        blocks.Dequeue();
      blocks.Enqueue((order, value));
      return;
    }

    if (start <= seek.Offset && start >= closestStart) {
      // Nearest source start, then highest order at equal starts.
      closestStart = start;
      hasAfter = false;
      blocks.Enqueue((order, value));
      while (blocks.Count > seek.Before + 1)
        blocks.Dequeue();
      return;
    }
    if (blocks.Count < seek.Limit)
      blocks.Enqueue((order, value));
    else
      hasAfter = true;
  }

  internal TranscriptMessagePage Finish(Func<T, TranscriptMessageBlock> read) =>
      new(blocks.Select(block => read(block.Value)).ToArray(), blocks.TryPeek(out var first) && first.Order > 0, hasAfter);
}
