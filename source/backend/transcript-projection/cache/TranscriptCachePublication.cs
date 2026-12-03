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

  internal void Add(TranscriptMarkdownBlock block, byte[] body) {
    if (failed)
      return;
    pending.Add(new(block.Id, block.Order, block.Source.Start, block.Source.End, block.ContentStamp, body,
        Anchorable: block.Kind == TranscriptMarkdownBlockKind.Markdown));
    count++;
    worstCaseCompressedBytes += BrotliEncoder.GetMaxCompressedLength(body.Length);
    if (worstCaseCompressedBytes >= PackTarget)
      Flush();
  }

  internal void Apply(TranscriptMarkdownListLayout layout) {
    if (!failed)
      failed = !TranscriptMessageProjection.TryCache(() => cache.Apply(token, layout));
  }

  internal void ReplaceSuffix(int firstOrder) {
    if (failed || !Flush()) return;
    failed = !TranscriptMessageProjection.TryCache(() => cache.ReplaceSuffix(token, firstOrder));
    count = firstOrder;
  }

  internal TranscriptCachePublication? Restart() =>
      TranscriptMessageProjection.TryCache(() => cache.BeginMessage(token)) is { } next ? new(cache, next) : null;

  internal void Complete() {
    if (!failed && Flush())
      TranscriptMessageProjection.TryCache(() => cache.CompleteMessage(token, count));
  }

  private bool Flush() {
    failed = pending.Count != 0 && !TranscriptMessageProjection.TryCache(() => cache.Publish(token, pending));
    pending.Clear();
    worstCaseCompressedBytes = 0;
    return !failed;
  }
}
