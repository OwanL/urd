using System.Text;
using Urd.Core.MarkdownRendering;

namespace Urd.Core.TranscriptProjection;

// Ephemeral Markdown is optional. Keep the original text available when the projection exceeds its budget.
internal static class TranscriptMarkdownPreview {
  private const int MaxSourceBytes = 64 * 1024;
  private const int MaxEncodedBytes = 256 * 1024;

  internal static IReadOnlyList<TranscriptMarkdownBlock>? Format(string source, Guid sourceId,
      int offset = 0, bool singleBlock = false, bool localImages = false, CancellationToken cancellation = default) {
    cancellation.ThrowIfCancellationRequested();
    ReadOnlySpan<char> text = source.AsSpan(offset);
    if (text.Length > MaxSourceBytes || Encoding.UTF8.GetByteCount(text) > MaxSourceBytes || text.IsWhiteSpace())
      return null;

    var identity = new TranscriptMarkdownIdentity(sourceId, sourceId, 0);
    var blocks = new List<TranscriptMarkdownBlock>();
    int bytes = 0;
    try {
      foreach (var block in TranscriptMarkdownFormatter.Format(offset == 0 ? source : source[offset..],
          identity, localImages, pack: singleBlock, cancellation)) {
        if (singleBlock && blocks.Count == 1)
          return null;
        bytes += TranscriptMarkdownFormatter.Encode(block).Length;
        if (bytes > MaxEncodedBytes)
          return null;
        blocks.Add(block);
      }
      return blocks.Count == 0 ? null : blocks;
    } catch (Exception error) when (error is MarkdownAncestryLimitException or InvalidDataException) {
      return null;
    }
  }
}
