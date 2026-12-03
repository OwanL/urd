using System.IO.Compression;

namespace Urd.Core.TranscriptProjection.Cache;

// At most one decoded pack is retained per builder. No intermediate pack authorizes a read.
internal sealed class TranscriptCachePublication(TranscriptCache cache, TranscriptCacheToken token) {
  // Flush early enough for the final record and Brotli overhead to fit in the pack.
  private const int PackTarget = 224 * 1024;
  private readonly List<TranscriptCacheRecord> pending = [];
  private int worstCaseCompressedBytes;
  private int count;
  private bool failed;

  internal bool Failed => failed;

  internal void Add(TranscriptMarkdownBlock block, byte[] body) {
    if (failed)
      return;
    pending.Add(new(block.Id, block.Order, block.Source.Start, block.Source.End, block.ContentStamp, body,
        Anchorable: block.Kind == TranscriptMarkdownBlockKind.Markdown,
        SupportKeys: block.Kind == TranscriptMarkdownBlockKind.Value
            ? block.Values.Where(value => value.Key is not null).Select(value => TranscriptSupportKey.From(block.Identity, value)).Distinct().ToArray()
            : null));
    count++;
    worstCaseCompressedBytes += BrotliEncoder.GetMaxCompressedLength(body.Length);
    if (worstCaseCompressedBytes >= PackTarget)
      Flush();
  }

  internal void Apply(TranscriptMarkdownListLayout layout) {
    if (!failed)
      failed = !TranscriptMessageProjection.TryCache(() => cache.Apply(token, layout));
  }

  internal void Apply(TranscriptMarkdownReferenceRepair repair) => ApplyReferenceRepairs([repair]);

  // All repair coordinates refer to the same pre-repair manifest, in descending order.
  internal void ApplyReferenceRepairs(IReadOnlyList<TranscriptMarkdownReferenceRepair> repairs) {
    if (failed || repairs.Count == 0) return;
    long next = count;
    int previousFirst = count;
    foreach (var repair in repairs) {
      long end = (long)repair.FirstOrder + repair.OldCount;
      if (repair.FirstOrder < 0 || repair.OldCount <= 0 || end > previousFirst) {
        failed = true;
        return;
      }
      for (int i = 0; i < repair.Blocks.Count; i++) {
        if ((long)repair.Blocks[i].Order != (long)repair.FirstOrder + i) {
          failed = true;
          return;
        }
      }
      next += (long)repair.Blocks.Count - repair.OldCount;
      if (next < 0 || next > int.MaxValue) {
        failed = true;
        return;
      }
      previousFirst = repair.FirstOrder;
    }
    if (!Flush()) return;
    if (!TranscriptMessageProjection.TryCache(() => cache.ApplyReferenceRepairs(token, repairs))) {
      failed = true;
      return;
    }
    count -= repairs.Sum(repair => repair.OldCount);
    int lowerDelta = 0;
    for (int index = repairs.Count - 1; index >= 0; index--) {
      var repair = repairs[index];
      foreach (var raw in repair.Blocks) {
        var block = raw with { Order = checked(raw.Order + lowerDelta) };
        if (block.ContentStamp.Length == 0)
          block = TranscriptMarkdownFormatter.Stamp(block);
        byte[]? body = TranscriptMessageProjection.TryCache(() => TranscriptMarkdownFormatter.Encode(block));
        if (body is null) {
          failed = true;
          return;
        }
        Add(block, body);
      }
      lowerDelta += repair.Blocks.Count - repair.OldCount;
    }
    Flush();
  }

  internal void ReplaceSuffix(int firstOrder) {
    if (failed || !Flush()) return;
    failed = !TranscriptMessageProjection.TryCache(() => cache.ReplaceSuffix(token, firstOrder));
    count = firstOrder;
  }

  internal bool Complete() {
    if (failed || !Flush())
      return false;
    failed = !TranscriptMessageProjection.TryCache(() => cache.CompleteMessage(token, count));
    return !failed;
  }

  private bool Flush() {
    if (failed)
      return false;
    failed = pending.Count != 0 && !TranscriptMessageProjection.TryCache(() => cache.Publish(token, pending));
    pending.Clear();
    worstCaseCompressedBytes = 0;
    return !failed;
  }
}
