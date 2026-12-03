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
    pending.Add(new(block.Id, block.Order, block.Source.Start, block.Source.End, block.ContentStamp, body));
    count++;
    worstCaseCompressedBytes += BrotliEncoder.GetMaxCompressedLength(body.Length);
    if (worstCaseCompressedBytes >= PackTarget)
      Flush();
  }

  internal bool Complete() {
    if (failed || !Flush())
      return false;
    failed = !TranscriptCache.TryCache(() => cache.CompleteMessage(token, count));
    return !failed;
  }

  private bool Flush() {
    if (failed)
      return false;
    failed = pending.Count != 0 && !TranscriptCache.TryCache(() => cache.Publish(token, pending));
    pending.Clear();
    worstCaseCompressedBytes = 0;
    return !failed;
  }
}
