using System.Security.Cryptography;
using System.Text.Json;
using Urd.Core.MarkdownRendering;

namespace Urd.Core.TranscriptProjection;

// Detached whole-message oracle. Parse once so late definitions and GFM block
// grammar have their normal interpretation, then partition the typed result.
internal static class TranscriptMarkdownFormatter {
  internal const int RepresentationVersion = 9;
  internal const int MaxEncodedBytes = 16 * 1024;
  internal const int MaxRecords = 256;
  internal const int TargetSourceBytes = 4 * 1024;
  internal static int HeaderBytes { get; } = MeasureHeader();

  internal static IEnumerable<TranscriptMarkdownBlock> Format(string source, TranscriptMarkdownIdentity identity,
      bool localImages = true, int sourceUtf8Offset = 0, int firstOrder = 0, CancellationToken cancellation = default) {
    ArgumentNullException.ThrowIfNull(source);
    ArgumentOutOfRangeException.ThrowIfNegative(sourceUtf8Offset);
    ArgumentOutOfRangeException.ThrowIfNegative(firstOrder);
    return SliceData(MarkdownParser.ParseProjection(source, localImages, priorDefinitions: null, cancellation), identity,
        sourceUtf8Offset, firstOrder, cancellation).Select(Stamp);
  }

  internal static IEnumerable<TranscriptMarkdownBlock> FormatRebuild(string source, TranscriptMarkdownIdentity identity,
      bool localImages, CancellationToken cancellation) =>
    SliceData(MarkdownParser.ParseRebuild(source, localImages, cancellation), identity, 0, 0, cancellation).Select(Stamp);

  internal static IEnumerable<TranscriptMarkdownBlock> FormatSimplified(string source, TranscriptMarkdownIdentity identity,
      bool localImages, CancellationToken cancellation) =>
    SliceData(MarkdownParser.ParseRebuild(source, localImages, cancellation, boundedAttributes: true), identity,
        0, 0, cancellation).Select(Stamp);

  internal static TranscriptStoredMarkdownWindow ReadStored(string source, TranscriptMarkdownIdentity identity,
      int? sourceUtf8Offset, int limit, bool localImages = true, CancellationToken cancellation = default) {
    ArgumentNullException.ThrowIfNull(source);
    return TryReadStored(Chunk(source), identity, sourceUtf8Offset, limit, localImages, cancellation)
        ?? ReadWholeWindow(source, identity, sourceUtf8Offset, limit, localImages, cancellation);
  }

  internal static TranscriptStoredMarkdownWindow? TryReadStored(IEnumerable<string> source, TranscriptMarkdownIdentity identity,
      int? sourceUtf8Offset, int limit, bool localImages, CancellationToken cancellation, bool deferUnprovedSettlement = false) {
    ValidateWindow(sourceUtf8Offset, limit);
    var window = new MessageWindowBuilder(sourceUtf8Offset, limit);
    if (!TrySettle(source, identity, localImages, block => window.Add(new(block, 0)), window.Apply, cancellation,
        window.CanStopAt, update => window.BeginRevision(update), deferUnprovedSettlement))
      return null;
    if (window.HasReferenceGap) {
      if (deferUnprovedSettlement) throw new TranscriptSettlementRebuildException();
      return null;
    }
    var page = window.Finish();
    return new(page.Blocks.Select(item => Stamp(item.Block)).ToArray(), page.HasBefore, page.HasAfter);
  }

  // Stored history applies revisions to the bounded selected window, not a
  // replay buffer. No offscreen stamp or serialization is needed to seek.
  internal static bool TrySettle(IEnumerable<string> source, TranscriptMarkdownIdentity identity,
      bool localImages, Action<TranscriptMarkdownBlock> emit, Action<TranscriptMarkdownListLayout> applyLayout,
      CancellationToken cancellation,
      Func<int, int?, bool>? enough = null, Action<TranscriptMarkdownTailRevision>? beginRevision = null,
      bool deferUnprovedSettlement = false, TranscriptSupportCapture? capture = null, bool completeExtent = true) {
    cancellation.ThrowIfCancellationRequested();
    using var chunks = source.GetEnumerator();
    using var repair = new TranscriptSourceRanges(source, cancellation);
    var hasChunk = chunks.MoveNext();
    var tail = new TranscriptMarkdownTail(identity, localImages, stamp: false, deferUnprovedSettlement, capture);
    while (hasChunk) {
      var text = chunks.Current;
      hasChunk = chunks.MoveNext();
      TranscriptMarkdownTailRevision update;
      try {
        update = tail.Apply(tail.SourceUtf8Bytes, text, complete: completeExtent && !hasChunk, repair.Read, cancellation);
      } catch (TranscriptSettlementRebuildException) when (!deferUnprovedSettlement) {
        return false;
      }
      if (update.Work.RetainedUtf8Bytes > TranscriptMarkdownTail.MaximumRetainedSourceBytes) return false;
      beginRevision?.Invoke(update);
      if (update.ListLayout is { } layout) applyLayout(layout);
      foreach (var block in update.Settled) emit(block);
      if (enough?.Invoke(tail.SettledSeekThrough, update.ProvisionalFirstOrder) == true) return true;
    }
    return true;

  }

  static IEnumerable<string> Chunk(string source) {
    const int chunkChars = 16 * 1024;
    for (var start = 0; start < source.Length;) {
      var end = Math.Min(source.Length, start + chunkChars);
      if (end < source.Length && char.IsLowSurrogate(source[end])) end--;
      yield return start == 0 && end == source.Length ? source : source[start..end];
      start = end;
    }
  }

  // Preserve grammar and resolution for cases the checkpoint cannot prove.
  internal static TranscriptStoredMarkdownWindow ReadWholeWindow(string source, TranscriptMarkdownIdentity identity,
      int? sourceUtf8Offset, int limit, bool localImages, CancellationToken cancellation) {
    ArgumentNullException.ThrowIfNull(source);
    ValidateWindow(sourceUtf8Offset, limit);
    cancellation.ThrowIfCancellationRequested();
    var data = MarkdownParser.ParseRebuild(source, localImages, cancellation);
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

  static void ValidateWindow(int? sourceUtf8Offset, int limit) {
    // -1 requests the first block even if multiple blocks start at offset zero.
    if (sourceUtf8Offset is int offset) ArgumentOutOfRangeException.ThrowIfLessThan(offset, -1);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
  }

  internal static IEnumerable<TranscriptMarkdownBlock> SliceData(MarkdownRenderData data,
      TranscriptMarkdownIdentity identity, int sourceUtf8Offset, int firstOrder, CancellationToken cancellation = default) =>
      SliceData(data, identity, sourceUtf8Offset, firstOrder, null, cancellation);

  internal static IEnumerable<TranscriptMarkdownBlock> SliceData(MarkdownRenderData data,
      TranscriptMarkdownIdentity identity, int sourceUtf8Offset, int firstOrder, TranscriptSupportCapture? capture,
      CancellationToken cancellation) {
    cancellation.ThrowIfCancellationRequested();
    _ = checked(data.SourceUtf8Bytes + sourceUtf8Offset);
    using var slicer = new TranscriptMarkdownSlicer(data, identity, sourceUtf8Offset, firstOrder, capture, cancellation);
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
