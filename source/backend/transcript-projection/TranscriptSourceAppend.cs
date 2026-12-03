using System.Text;
using Urd.Core.MarkdownRendering;
using Urd.Core.Sessions;
using Urd.Core.Storage;

namespace Urd.Core.TranscriptProjection;

// Decodes immutable source outside the bounded storage transactions that capture it.
internal static class TranscriptSourceAppend {
  internal static string ReadWhole(MessageContentReader content, MessageContentExtent extent,
      CancellationToken cancellation) {
    if (extent.From.Message.Role != MessageRole.Assistant)
      return MessageMarkdownSourceReader.Read(content, extent, cancellation).Source;
    var source = new StringBuilder();
    foreach (string chunk in Read(content, extent, extent.From.SegmentIndex, cancellation))
      source.Append(chunk);
    return source.ToString();
  }

  internal static (string Text, int Segments) ReadBatch(MessageContentReader content,
      MessageContentExtent extent, long nextSegment) {
    List<byte[]> batch = content.ReadOutputBatch(extent, nextSegment);
    int chars = batch.Sum(bytes => StorageText.StrictUtf8.GetCharCount(bytes));
    string text = string.Create(chars, batch, static (destination, chunks) => {
      foreach (byte[] bytes in chunks) {
        int count = StorageText.StrictUtf8.GetChars(bytes, destination);
        destination = destination[count..];
      }
    });
    return (text, batch.Count);
  }

  private static IEnumerable<string> Read(MessageContentReader content, MessageContentExtent extent,
      long nextSegment, CancellationToken cancellation) {
    long end = extent.AvailableThrough.SegmentIndex;
    for (long index = nextSegment; index < end;) {
      cancellation.ThrowIfCancellationRequested();
      List<byte[]> batch = content.ReadOutputBatch(extent, index);
      foreach (byte[] chunk in batch) {
        cancellation.ThrowIfCancellationRequested();
        yield return StorageText.StrictUtf8.GetString(chunk);
      }
      index += batch.Count;
    }
  }
}
