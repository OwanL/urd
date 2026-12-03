namespace Urd.Core.TranscriptProjection.Cache;

// At most one decoded pack is retained per builder. No intermediate pack authorizes a read.
internal sealed class TranscriptCachePublication(TranscriptCache cache, TranscriptCacheToken token) {
  private readonly List<TranscriptCacheRecord> pending = [];
  private int bytes;
  private int count;
  private bool failed;

  internal void Add(TranscriptMarkdownBlock block, byte[] body) {
    if (failed)
      return;
    pending.Add(new(block.Id, block.Order, block.Source.Start, block.Source.End, block.ContentStamp, body,
        Anchorable: block.Kind == TranscriptMarkdownBlockKind.Markdown));
    count++;
    bytes += body.Length;
    if (bytes >= 128 * 1024)
      Flush();
  }

  internal void Complete() {
    if (!failed && Flush())
      TranscriptMessageProjection.TryCache(() => cache.CompleteMessage(token, count));
  }

  private bool Flush() {
    failed = pending.Count != 0 && !TranscriptMessageProjection.TryCache(() => cache.Publish(token, pending));
    pending.Clear();
    bytes = 0;
    return !failed;
  }
}
