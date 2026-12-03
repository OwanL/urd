using System.Text;
using Urd.Core.MarkdownRendering;

namespace Urd.Core.TranscriptProjection;

// One instance consumes a single committed append-only source identity. The
// caller serializes Apply and keeps any settled blocks it needs for publication.
internal sealed class TranscriptMarkdownTail(TranscriptMarkdownIdentity identity, bool localImages = true) {
  static readonly Encoding Utf8 = new UTF8Encoding(false, true);
  string source = "";
  int sourceOffset;
  int firstOrder;
  TranscriptMarkdownFenceCheckpoint? fence;
  long revision;
  bool complete;

  internal int SourceUtf8Bytes { get; private set; }

  // A committed append may split line endings but must start/end on Unicode
  // scalar boundaries. An edited or replaced message needs a new instance.
  internal TranscriptMarkdownTailRevision Apply(int expectedUtf8Offset, string text, bool complete = false) {
    if (this.complete)
      throw new InvalidOperationException("The Markdown tail is complete.");
    if (expectedUtf8Offset != SourceUtf8Bytes)
      throw new ArgumentOutOfRangeException(nameof(expectedUtf8Offset), "Expected the next committed UTF-8 byte offset.");
    ArgumentNullException.ThrowIfNull(text);
    var addedBytes = Utf8.GetByteCount(text);
    var extent = checked(SourceUtf8Bytes + addedBytes);
    var input = string.Concat(source, text);
    var data = fence is null ? MarkdownParser.ParseProjection(input, localImages)
        : fence.Parse(input, localImages, sourceOffset, extent);
    var dataOffset = fence is null ? sourceOffset : 0;
    var blocks = TranscriptMarkdownFormatter.FormatData(data, identity, dataOffset, firstOrder).ToArray();
    var formattedBytes = extent - sourceOffset + (fence?.SyntheticBytes ?? 0L);
    var count = complete ? blocks.Length : 0;
    var retained = complete ? "" : input;
    var nextFence = fence;
    if (!complete) {
      var candidate = fence ?? TranscriptMarkdownFenceCheckpoint.Find(input, sourceOffset, data);
      if (candidate is not null) {
        var closingCut = candidate.ClosingCut(input, sourceOffset, data, dataOffset);
        if (closingCut >= 0) {
          count = Array.FindLastIndex(blocks, candidate.IsBlock) + 1;
          retained = input[closingCut..];
          nextFence = null;
        } else {
          for (var index = blocks.Length - 1; index > 0; index--) {
            if (!candidate.IsBlock(blocks[index]) || !TranscriptMarkdownFenceCheckpoint.TryBodyCut(
                blocks[index], input, sourceOffset, out var cut, out var line)) continue;
            count = index;
            retained = input[cut..];
            nextFence = candidate with { Line = line };
            break;
          }
        }
      }
      if (count == 0 && fence is null) {
        var (settledCount, cut) = TranscriptMarkdownTailCheckpoint.Find(input, sourceOffset, data, blocks);
        if (settledCount > 0) {
          count = settledCount;
          retained = input[cut..];
        }
      }
    }
    var retainedBytes = ReferenceEquals(retained, input) ? extent - sourceOffset : Utf8.GetByteCount(retained);
    var nextOrder = checked(firstOrder + count);
    source = retained;
    sourceOffset = extent - retainedBytes;
    fence = complete ? null : nextFence;
    firstOrder = nextOrder;
    SourceUtf8Bytes = extent;
    this.complete = complete;
    return new(++revision, extent, complete, count == 0 ? [] : blocks[..count], count == blocks.Length ? [] : blocks[count..],
      new(addedBytes, formattedBytes, retainedBytes));
  }
}
