using System.Text;
using Urd.Core.Sessions;
using Urd.Core.Storage;

namespace Urd.Core.TranscriptProjection;

// Decodes immutable source outside the bounded storage transactions that capture it.
internal static class TranscriptMessageSource {
  internal static string ReadWhole(MessageContentReader content, MessageContentExtent extent,
      CancellationToken cancellation) {
    var source = new StringBuilder();
    foreach (string chunk in Read(content, extent, cancellation))
      source.Append(chunk);
    return source.ToString();
  }

  internal static IEnumerable<string> Read(MessageContentReader content, MessageContentExtent extent,
      CancellationToken cancellation) => extent.From.Message.Role == MessageRole.Assistant
        ? ReadOutput(content, extent, cancellation) : ReadInput(content, extent, cancellation);

  private static IEnumerable<string> ReadInput(MessageContentReader content, MessageContentExtent extent,
      CancellationToken cancellation) {
    long length = long.MaxValue;
    for (var cursor = extent.From; cursor.Utf8Offset < length;) {
      cancellation.ThrowIfCancellationRequested();
      var segment = content.ReadSourceSegment(extent, cursor);
      length = segment.ByteLength;
      var end = Math.Min(StorageText.MaximumBytes, segment.Prefix.Length);
      while (end < segment.Prefix.Length && (segment.Prefix[end] & 0xc0) == 0x80) end--;
      if (end == 0 && cursor.Utf8Offset != length)
        throw new InvalidDataException("A committed user message could not be read.");
      yield return StorageText.StrictUtf8.GetString(segment.Prefix, 0, end);
      cursor = cursor with { Utf8Offset = checked(cursor.Utf8Offset + end) };
    }
  }

  private static IEnumerable<string> ReadOutput(MessageContentReader content, MessageContentExtent extent,
      CancellationToken cancellation) {
    long end = extent.AvailableThrough.SegmentIndex;
    for (long index = extent.From.SegmentIndex; index < end;) {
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
