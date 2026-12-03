using System.Buffers.Binary;
using System.Text.Json;
using Urd.Core.MarkdownRendering;
using Urd.Core.Storage;
using Urd.Core.TranscriptProjection;

namespace Urd.Server;

// One request on stdin; one bounded block at a time on stdout. Zero-length
// output is the success trailer and must be followed by EOF and a successful exit.
internal static class TranscriptExactRebuildWire {
  private const int MaximumRequestBytes = 8 * 1024;
  internal const int Version = 1;

  internal static async Task WriteRequestAsync(Stream input, TranscriptExactRebuildRequest request,
      CancellationToken cancellation) {
    byte[] body = JsonSerializer.SerializeToUtf8Bytes(request, MarkdownRenderJson.Options);
    if (body.Length > MaximumRequestBytes)
      throw new InvalidDataException("The transcript rebuild request is too large.");
    var length = new byte[sizeof(int)];
    BinaryPrimitives.WriteInt32LittleEndian(length, body.Length);
    await input.WriteAsync(length, cancellation);
    await input.WriteAsync(body, cancellation);
    await input.FlushAsync(cancellation);
  }

  internal static TranscriptExactRebuildRequest ReadRequest(Stream input) {
    Span<byte> length = stackalloc byte[sizeof(int)];
    input.ReadExactly(length);
    int size = BinaryPrimitives.ReadInt32LittleEndian(length);
    if (size is <= 0 or > MaximumRequestBytes)
      throw new InvalidDataException("The transcript rebuild request has an invalid length.");
    var body = new byte[size];
    input.ReadExactly(body);
    return JsonSerializer.Deserialize<TranscriptExactRebuildRequest>(body, MarkdownRenderJson.Options)
        ?? throw new InvalidDataException("The transcript rebuild request is missing.");
  }

  internal static void WriteBlock(Stream output, ReadOnlySpan<byte> body) {
    Span<byte> length = stackalloc byte[sizeof(int)];
    BinaryPrimitives.WriteInt32LittleEndian(length, body.Length);
    output.Write(length);
    output.Write(body);
  }

  internal static async Task ReadResultAsync(Stream output, TranscriptMarkdownIdentity identity,
      Action<TranscriptMarkdownBlock, byte[]> acceptUnpublished, CancellationToken cancellation) {
    var length = new byte[sizeof(int)];
    int nextOrder = 0;
    while (true) {
      await output.ReadExactlyAsync(length, cancellation);
      int size = BinaryPrimitives.ReadInt32LittleEndian(length);
      if (size < 0 || size > TranscriptMarkdownFormatter.MaxEncodedBytes)
        throw new InvalidDataException("The transcript rebuild sent an invalid block length.");
      if (size == 0) {
        if (await output.ReadAsync(length.AsMemory(0, 1), cancellation) != 0)
          throw new InvalidDataException("The transcript rebuild sent data after its trailer.");
        return;
      }
      var body = new byte[size];
      await output.ReadExactlyAsync(body, cancellation);
      var block = TranscriptMarkdownFormatter.Decode(body);
      if (block.Identity != identity || block.Order != nextOrder++)
        throw new InvalidDataException("The transcript rebuild sent a mismatched block.");
      cancellation.ThrowIfCancellationRequested();
      acceptUnpublished(block, body);
    }
  }
}

internal sealed record TranscriptExactRebuildRequest(int Version, int Representation, string DatabasePath,
    MessageContentExtent Extent, TranscriptMarkdownIdentity Identity);
