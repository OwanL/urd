using System.Security.Cryptography;
using System.Text.Json;
using Urd.Core.MarkdownRendering;

namespace Urd.Core.TranscriptProjection;

// Detached whole-message oracle. Parse once so late definitions and GFM block
// grammar have their normal interpretation, then partition the typed result.
internal static class TranscriptMarkdownFormatter {
  internal const int RepresentationVersion = 2;
  internal const int MaxEncodedBytes = 16 * 1024;
  internal const int MaxRecords = 256;
  internal const int TargetSourceBytes = 4 * 1024;
  internal static int HeaderBytes { get; } = MeasureHeader();

  internal static IEnumerable<TranscriptMarkdownBlock> Format(string source, TranscriptMarkdownIdentity identity,
      bool localImages = true, int sourceUtf8Offset = 0, int firstOrder = 0, CancellationToken cancellation = default) {
    ArgumentNullException.ThrowIfNull(source);
    ArgumentOutOfRangeException.ThrowIfNegative(sourceUtf8Offset);
    ArgumentOutOfRangeException.ThrowIfNegative(firstOrder);
    return SliceData(MarkdownParser.ParseProjection(source, localImages, cancellation), identity,
        sourceUtf8Offset, firstOrder, cancellation).Select(Stamp);
  }

  internal static IEnumerable<TranscriptMarkdownBlock> FormatData(MarkdownRenderData data,
      TranscriptMarkdownIdentity identity, int sourceUtf8Offset, int firstOrder) =>
    SliceData(data, identity, sourceUtf8Offset, firstOrder).Select(Stamp);

  // Preserve late definitions and GFM grammar with a whole-message parse.
  // Do not seal offscreen blocks or retain the parse tree after the request.
  internal static TranscriptStoredMarkdownWindow ReadStored(string source, TranscriptMarkdownIdentity identity,
      int? sourceUtf8Offset, int limit, bool localImages = true, CancellationToken cancellation = default) {
    ArgumentNullException.ThrowIfNull(source);
    // -1 requests the first block even if multiple blocks start at offset zero.
    if (sourceUtf8Offset is int offset) ArgumentOutOfRangeException.ThrowIfLessThan(offset, -1);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
    cancellation.ThrowIfCancellationRequested();
    var data = MarkdownParser.ParseProjection(source, localImages, cancellation);
    var blocks = new Queue<TranscriptMarkdownBlock>();
    var closest = -1;
    var hasAfter = false;
    foreach (var block in SliceData(data, identity, 0, 0, cancellation)) {
      if (sourceUtf8Offset is null) {
        if (blocks.Count == limit) blocks.Dequeue();
      } else if (block.Kind == TranscriptMarkdownBlockKind.Markdown && block.Source.Start <= sourceUtf8Offset.Value
          && block.Source.Start >= closest) {
        closest = block.Source.Start;
        blocks.Clear();
        hasAfter = false;
      }
      if (blocks.Count < limit) {
        blocks.Enqueue(block);
      } else {
        hasAfter = true;
        if (sourceUtf8Offset == -1) break;
      }
    }
    cancellation.ThrowIfCancellationRequested();
    return new(blocks.Select(Stamp).ToArray(), blocks.TryPeek(out var first) && first.Order > 0, hasAfter);
  }

  static IEnumerable<TranscriptMarkdownBlock> SliceData(MarkdownRenderData data,
      TranscriptMarkdownIdentity identity, int sourceUtf8Offset, int firstOrder, CancellationToken cancellation = default) {
    cancellation.ThrowIfCancellationRequested();
    _ = checked(data.SourceUtf8Bytes + sourceUtf8Offset);
    using var slicer = new TranscriptMarkdownSlicer(data, identity, sourceUtf8Offset, firstOrder);
    foreach (var block in slicer.Slice()) {
      cancellation.ThrowIfCancellationRequested();
      yield return block;
    }
  }

  internal static byte[] Encode(TranscriptMarkdownBlock block) {
    Validate(block);
    var encoded = Serialize(block);
    CheckLength(encoded.Length);
    return encoded;
  }

  internal static TranscriptMarkdownBlock Decode(ReadOnlySpan<byte> encoded) {
    CheckLength(encoded.Length);
    // Cached blocks decode with less allocation using the runtime Web JSON metadata.
    var block = JsonSerializer.Deserialize<TranscriptMarkdownBlock>(encoded, MarkdownRenderJson.Options)
        ?? throw new InvalidDataException("Missing transcript markdown block.");
    Validate(block);
    return block;
  }

  internal static TranscriptMarkdownBlock Stamp(TranscriptMarkdownBlock block) {
    // Reranking does not change content. All source-bearing render fields,
    // container layout, resolved values and continuation flags do.
    var payload = Serialize(block with { Order = 0, Identity = block.Identity with { EntryOrder = 0 } });
    return block with { ContentStamp = Convert.ToHexString(SHA256.HashData(payload)) };
  }

  static byte[] Serialize(TranscriptMarkdownBlock block) =>
    JsonSerializer.SerializeToUtf8Bytes(block, TranscriptMarkdownJson.Default.TranscriptMarkdownBlock);

  static int MeasureHeader() => Serialize(new(new('F', 64), int.MaxValue,
      new(Guid.Empty, Guid.Empty, long.MinValue), int.MaxValue, TranscriptMarkdownBlockKind.Value,
      new(int.MaxValue, int.MaxValue), new('F', 64), new(int.MaxValue, int.MaxValue), [], [], [])).Length;

  static void CheckLength(int length) {
    if (length == 0 || length > MaxEncodedBytes)
      throw new InvalidDataException("Transcript markdown block exceeds the encoded byte budget or is empty.");
  }

  static void Validate(TranscriptMarkdownBlock block) {
    if (block.RepresentationVersion != RepresentationVersion || block.Order < 0 || block.Source.Start < 0
        || block.Source.End < block.Source.Start || block.Contexts is null || block.Text is null || block.Values is null
        || block.RecordCount > MaxRecords || block.Id is not { Length: > 0 and <= 64 }
        || block.ContentStamp is not { Length: 64 })
      throw new InvalidDataException("Invalid transcript markdown block header.");
    if (block.Kind is not (TranscriptMarkdownBlockKind.Markdown or TranscriptMarkdownBlockKind.Value))
      throw new InvalidDataException("Invalid transcript markdown block kind.");
    if (block.Kind == TranscriptMarkdownBlockKind.Value
        && (block.Contexts.Count != 0 || block.Text.Count != 0 || block.Values.Count == 0))
      throw new InvalidDataException("Invalid transcript markdown value block.");
    for (var index = 0; index < block.Contexts.Count; index++) {
      var context = block.Contexts[index];
      if (context.Parent < 0 || context.Parent > index || context.TextStart < 0 || context.TextStart > block.Text.Count)
        throw new InvalidDataException("Invalid transcript markdown context.");
    }
    if (block.Text.Any(piece => piece.Context < 1 || piece.Context > block.Contexts.Count || piece.Text is null)
        || block.Values.Any(value => value.Context < 0 || value.Context > block.Contexts.Count || value.Text is null))
      throw new InvalidDataException("Invalid transcript markdown render record.");
  }
}
