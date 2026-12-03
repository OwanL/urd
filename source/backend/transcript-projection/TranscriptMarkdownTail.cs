using System.Text;
using Urd.Core.MarkdownRendering;

namespace Urd.Core.TranscriptProjection;

// One instance consumes a single committed append-only source identity. The
// caller serializes Apply and keeps any settled blocks it needs for publication.
internal sealed class TranscriptMarkdownTail(TranscriptMarkdownIdentity identity, bool localImages = true,
    bool stamp = true) {
  static readonly Encoding Utf8 = new UTF8Encoding(false, true);
  string source = "";
  int sourceOffset;
  int firstOrder;
  TranscriptMarkdownFenceCheckpoint? fence;
  TranscriptMarkdownTableCheckpoint? table;
  TranscriptMarkdownContainerCheckpoint? container;
  TranscriptMarkdownHtmlCheckpoint? html;
  OpenList? openList;
  long revision;
  bool complete;

  internal int SourceUtf8Bytes { get; private set; }
  internal int SettledSeekThrough => complete ? SourceUtf8Bytes : Math.Min(sourceOffset, fence?.SeekBarrier ?? int.MaxValue);

  // A committed append may split line endings but must start/end on Unicode
  // scalar boundaries. An edited or replaced message needs a new instance.
  internal TranscriptMarkdownTailRevision Apply(int expectedUtf8Offset, string text, bool complete = false,
      CancellationToken cancellation = default) {
    if (this.complete)
      throw new InvalidOperationException("The Markdown tail is complete.");
    if (expectedUtf8Offset != SourceUtf8Bytes)
      throw new ArgumentOutOfRangeException(nameof(expectedUtf8Offset), "Expected the next committed UTF-8 byte offset.");
    ArgumentNullException.ThrowIfNull(text);
    cancellation.ThrowIfCancellationRequested();
    var addedBytes = Utf8.GetByteCount(text);
    var extent = checked(SourceUtf8Bytes + addedBytes);
    var input = string.Concat(source, text);
    var syntheticBytes = fence?.SyntheticBytes ?? table?.SyntheticBytes ?? container?.SyntheticBytes ?? html?.SyntheticBytes ?? 0;
    var data = fence?.Parse(input, localImages, sourceOffset, extent)
        ?? table?.Parse(input, localImages, sourceOffset, extent)
        ?? container?.Parse(input, localImages, sourceOffset, extent)
        ?? html?.Parse(input, sourceOffset, extent, localImages, cancellation)
        ?? MarkdownParser.ParseProjection(input, localImages, cancellation);
    var dataOffset = syntheticBytes == 0 ? sourceOffset : 0;
    var layout = ObserveListLayout(data, dataOffset);
    var blocks = TranscriptMarkdownFormatter.SliceData(data, identity, dataOffset, firstOrder, cancellation).ToArray();
    if (stamp)
      for (var i = 0; i < blocks.Length; i++) blocks[i] = TranscriptMarkdownFormatter.Stamp(blocks[i]);
    var formattedBytes = extent - sourceOffset + (long)syntheticBytes;
    var count = complete ? blocks.Length : 0;
    var retained = complete ? "" : input;
    if (!complete) {
      var barrier = TranscriptMarkdownReferenceGate.FindBarrier(input, data, syntheticBytes == 0 ? 0 : sourceOffset);
      var cut = FindCut(input, data, dataOffset, blocks, barrier);
      if (cut.Count > 0) {
        count = cut.Count;
        retained = input[cut.Chars..];
        (fence, table, container, html) = (cut.Fence, cut.Table, cut.Container, cut.Html);
        TrackList(data, dataOffset);
      }
    }
    var retainedBytes = ReferenceEquals(retained, input) ? extent - sourceOffset : Utf8.GetByteCount(retained);
    source = retained;
    sourceOffset = extent - retainedBytes;
    firstOrder = checked(firstOrder + count);
    SourceUtf8Bytes = extent;
    this.complete = complete;
    return new(++revision, extent, complete, count == 0 ? [] : blocks[..count], count == blocks.Length ? [] : blocks[count..],
      new(addedBytes, formattedBytes, retainedBytes), layout,
      complete ? null : openList?.FirstOrder);
  }

  TranscriptMarkdownListLayout? ObserveListLayout(MarkdownRenderData data, int dataOffset) {
    if (openList is not { } list) return null;
    var loose = IsLoose(data, dataOffset, list.Start);
    if (loose == list.Loose) return null;
    openList = list with { Loose = loose };
    return new(list.Start, list.FirstOrder, firstOrder, loose);
  }

  void TrackList(MarkdownRenderData data, int dataOffset) {
    if (container?.ProvisionalListStart is not int start) {
      openList = null;
    } else if (openList is not { } list || list.Start != start) {
      openList = new(start, firstOrder, IsLoose(data, dataOffset, start));
    }
  }

  static bool IsLoose(MarkdownRenderData data, int dataOffset, int start) {
    foreach (var context in data.Contexts)
      if (context.Kind == MarkdownElementKind.List && context.Source.Start + dataOffset == start) return context.Loose;
    throw new InvalidOperationException("A resumed Markdown list must preserve its origin.");
  }

  Cut FindCut(string input, MarkdownRenderData data, int dataOffset, TranscriptMarkdownBlock[] blocks, int barrier) {
    if (html is not null) return HtmlCut(html, input, data, dataOffset, blocks, barrier);
    Cut result = default;
    if (fence is null && table is null && container is null) {
      var root = TranscriptMarkdownTailCheckpoint.Find(input, sourceOffset, data, blocks, barrier);
      result = new(root.Count, root.Cut);
      if (TranscriptMarkdownHtmlCheckpoint.Find(input, sourceOffset, data) is { } literal)
        result = Later(result, HtmlCut(literal, input, data, dataOffset, blocks, barrier));
    }
    if (table is null && container is null && (fence ?? TranscriptMarkdownFenceCheckpoint.Find(input, sourceOffset, data)) is { } code)
      result = Later(result, FenceCut(code, input, data, dataOffset, blocks, barrier));
    if (fence is null && container is null && (table ?? TranscriptMarkdownTableCheckpoint.Find(input, sourceOffset, data)) is { } rows)
      result = Later(result, TableCut(rows, input, data, dataOffset, blocks, barrier));
    if (fence is null && table is null && (container ?? TranscriptMarkdownContainerCheckpoint.Find(input, sourceOffset, data)) is { } group)
      result = Later(result, ContainerCut(group, input, data, dataOffset, blocks, barrier));
    return result;
  }

  Cut FenceCut(TranscriptMarkdownFenceCheckpoint candidate, string input, MarkdownRenderData data, int dataOffset,
      TranscriptMarkdownBlock[] blocks, int barrier) {
    var closing = candidate.ClosingCut(input, sourceOffset, data, dataOffset);
    if (closing > 0 && closing <= barrier)
      return new(Array.FindLastIndex(blocks, candidate.IsBlock) + 1, closing);
    if (!candidate.CanCutBody(data, dataOffset)) return default;
    for (var index = blocks.Length - 1; index > 0; index--) {
      if (candidate.IsBlock(blocks[index]) && candidate.TryBodyCut(
          blocks[index - 1], blocks[index], input, sourceOffset, out var cut, out var line) && cut <= barrier)
        return new(index, cut, Fence: candidate.Resume(line, blocks.AsSpan(0, index)));
    }
    return default;
  }

  Cut TableCut(TranscriptMarkdownTableCheckpoint candidate, string input, MarkdownRenderData data, int dataOffset,
      TranscriptMarkdownBlock[] blocks, int barrier) {
    var closing = candidate.ClosingCut(input, sourceOffset, data, dataOffset);
    if (closing > 0 && closing <= barrier)
      return new(Array.FindLastIndex(blocks, candidate.IsBlock) + 1, closing);
    var (count, cut, next) = candidate.FindBodyCut(input, sourceOffset, data, dataOffset, blocks);
    return cut <= barrier ? new(count, cut, Table: next) : default;
  }

  Cut ContainerCut(TranscriptMarkdownContainerCheckpoint candidate, string input, MarkdownRenderData data, int dataOffset,
      TranscriptMarkdownBlock[] blocks, int barrier) {
    var closing = candidate.ClosingCut(input, sourceOffset, data, dataOffset);
    if (closing > 0 && closing <= barrier)
      return new(Array.FindLastIndex(blocks, candidate.IsBlock) + 1, closing);
    for (var index = blocks.Length - 1; index > 0; index--) {
      var next = candidate.TryCut(blocks[index], input, sourceOffset, data, dataOffset, out var cut);
      if (next is not null && cut <= barrier)
        return new(index, cut, Container: next);
    }
    return default;
  }

  Cut HtmlCut(TranscriptMarkdownHtmlCheckpoint candidate, string input, MarkdownRenderData data, int dataOffset,
      TranscriptMarkdownBlock[] blocks, int barrier) {
    var closing = candidate.ClosingCut(input, sourceOffset, data, dataOffset);
    if (closing > 0 && closing <= barrier)
      return new(Array.FindLastIndex(blocks, candidate.IsBlock) + 1, closing);
    for (var index = blocks.Length - 1; index > 0; index--) {
      var cut = candidate.BodyCut(blocks[index], input, sourceOffset);
      if (cut > 0 && cut <= barrier) return new(index, cut, Html: candidate);
    }
    return default;
  }

  static Cut Later(Cut current, Cut candidate) => candidate.Count > 0 && candidate.Chars > current.Chars ? candidate : current;

  readonly record struct OpenList(int Start, int FirstOrder, bool Loose);

  readonly record struct Cut(int Count, int Chars, TranscriptMarkdownFenceCheckpoint? Fence = null,
      TranscriptMarkdownTableCheckpoint? Table = null, TranscriptMarkdownContainerCheckpoint? Container = null,
      TranscriptMarkdownHtmlCheckpoint? Html = null);
}
