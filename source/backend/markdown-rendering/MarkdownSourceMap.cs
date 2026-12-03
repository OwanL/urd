using System.Buffers;
using System.Text;

namespace Urd.Core.MarkdownRendering;

// ASCII source needs no map. Other source keeps sparse checkpoints rather
// than sorting and storing an entry for every context and text fragment.
internal sealed class MarkdownSourceMap {
  const int Stride = 64;
  readonly string source;
  readonly int[] checkpoints;

  internal MarkdownSourceMap(string source) {
    this.source = source;
    if (Ascii.IsValid(source)) {
      checkpoints = [];
      Length = source.Length;
      return;
    }
    checkpoints = new int[source.Length / Stride + 1];
    for (var index = 1; index < checkpoints.Length; index++) {
      var start = ScalarBoundary(index * Stride - Stride);
      var end = ScalarBoundary(index * Stride);
      checkpoints[index] = checked(checkpoints[index - 1] + Count(source.AsSpan(start, end - start)));
    }
    Length = checked(checkpoints[^1] + Count(source.AsSpan(ScalarBoundary((checkpoints.Length - 1) * Stride))));
  }

  internal int Length { get; }
  bool IsAscii => checkpoints.Length == 0;

  internal MarkdownSourceRange Convert(MarkdownSourceRange range) => new(Convert(range.Start), Convert(range.End));

  int Convert(int position) {
    if (position < 0 || position > source.Length)
      throw new InvalidOperationException("Parser source boundary is outside the source.");
    if (IsAscii) return position;
    if (position != ScalarBoundary(position))
      throw new InvalidOperationException("Parser source boundary splits a Unicode scalar.");
    var checkpoint = position / Stride;
    var start = ScalarBoundary(checkpoint * Stride);
    return checked(checkpoints[checkpoint] + Encoding.UTF8.GetByteCount(source.AsSpan(start, position - start)));
  }

  int ScalarBoundary(int position) => position > 0 && position < source.Length && char.IsLowSurrogate(source[position])
      ? position - 1 : position;

  static int Count(ReadOnlySpan<char> text) {
    var bytes = 0;
    while (!text.IsEmpty) {
      if (Rune.DecodeFromUtf16(text, out var rune, out var consumed) != OperationStatus.Done)
        throw new ArgumentException("Markdown source must contain valid Unicode scalars.", nameof(text));
      bytes += rune.Utf8SequenceLength;
      text = text[consumed..];
    }
    return bytes;
  }
}
