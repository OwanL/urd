using System.IO.Compression;

namespace Urd.Core.TranscriptProjection.Cache;

// At most one decoded pack is retained per builder. No intermediate pack authorizes a read.
internal sealed class TranscriptCachePublication(TranscriptCache cache, TranscriptCacheToken token) {
  // Leave room for one more bounded record and its Brotli overhead.
  private const int PackTarget = 224 * 1024;
  private readonly List<TranscriptCacheRecord> pending = [];
  private int worstCaseCompressedBytes;
  private int count;
  private bool failed;

  internal bool Failed => failed;

  internal void Add(TranscriptMarkdownBlock block, byte[] body) {
    // Hold the last pack until we know whether it can commit with the manifest.
    if (failed || (worstCaseCompressedBytes >= PackTarget && !Flush()))
      return;
    pending.Add(new(block.Id, block.Order, block.Source.Start, block.Source.End, block.ContentStamp, body));
    count++;
    worstCaseCompressedBytes += BrotliEncoder.GetMaxCompressedLength(body.Length);
  }

  internal bool Complete() => !failed && Flush(count);

  private bool Flush(int? finalCount = null) {
    failed = !TranscriptCache.TryCache(() => cache.Publish(token, pending, finalCount));
    pending.Clear();
    worstCaseCompressedBytes = 0;
    return !failed;
  }
}
