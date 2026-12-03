using System.Security.Cryptography;
using System.Text.Json;
using Urd.Core.MarkdownRendering;

namespace Urd.Core.TranscriptProjection;

// Detached whole-message oracle. Parse once so late definitions and GFM block
// grammar have their normal interpretation, then partition the typed result.
internal static class TranscriptMarkdownFormatter {
  // V4 cache bodies and wire blocks retain this representation version.
  internal const int RepresentationVersion = 9;
  internal const int MaxEncodedBytes = 16 * 1024;
  internal const int MaxRecords = 256;
  internal const int TargetSourceBytes = 4 * 1024;
  internal static int HeaderBytes { get; } = MeasureHeader();

  internal static IEnumerable<TranscriptMarkdownBlock> Format(string source, TranscriptMarkdownIdentity identity,
      bool localImages, CancellationToken cancellation) =>
    SliceData(MarkdownParser.ParseRebuild(source, localImages, cancellation), identity,
        0, 0, cancellation).Select(Stamp);

  internal static IEnumerable<TranscriptMarkdownBlock> SliceData(MarkdownRenderData data,
      TranscriptMarkdownIdentity identity, int sourceUtf8Offset, int firstOrder, CancellationToken cancellation = default) {
    cancellation.ThrowIfCancellationRequested();
    _ = checked(data.SourceUtf8Bytes + sourceUtf8Offset);
    using var slicer = new TranscriptMarkdownSlicer(data, identity, sourceUtf8Offset, firstOrder, cancellation);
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
