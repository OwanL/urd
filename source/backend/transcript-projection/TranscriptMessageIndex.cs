using System.IO.Compression;

namespace Urd.Core.TranscriptProjection;

// For a large completed message, keep independent compressed blocks so scrolling
// can seek without parsing the whole reply again. Never publish a partial index.
internal sealed class TranscriptMessageIndex {
  private readonly List<(int Start, byte[] Body)> blocks = [];
  internal int Bytes { get; private set; }

  internal bool TryAdd(int start, byte[] body) {
    Span<byte> buffer = stackalloc byte[BrotliEncoder.GetMaxCompressedLength(TranscriptMarkdownFormatter.MaxEncodedBytes)];
    if (!BrotliEncoder.TryCompress(body, buffer, out int length, quality: 1, window: 22))
      return false;
    Bytes += length + 64; // Include the byte array and its index slot.
    if (Bytes > TranscriptMessages.MaximumEntryBytes)
      return false;
    blocks.Add((start, buffer[..length].ToArray()));
    return true;
  }

  internal TranscriptMessagePage Read(TranscriptMessageSeek seek) {
    var window = new MessageWindowBuilder<int>(seek);
    for (int index = 0; index < blocks.Count; index++)
      window.Add(index, blocks[index].Start, index);
    return window.Finish(Decode);
  }

  private TranscriptMessageBlock Decode(int index) {
    Span<byte> body = stackalloc byte[TranscriptMarkdownFormatter.MaxEncodedBytes];
    if (!BrotliDecoder.TryDecompress(blocks[index].Body, body, out int length))
      throw new InvalidDataException("Invalid in-memory transcript block.");
    return new(TranscriptMarkdownFormatter.Decode(body[..length]), length);
  }
}
