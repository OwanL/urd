using System.Text;
using Urd.Core.MarkdownRendering;

namespace Urd.Core.TranscriptProjection;

// The accelerated grammar is an unindented top-level fence with a short
// opener. Markdig itself recognizes it, determines the closer and parses the
// retained lines. Neither a provider chunk nor a bare newline seals a slice.
internal sealed record TranscriptMarkdownFenceCheckpoint(int Start, string Opener, int Line) {
  // One hidden code line makes the real group a continuation. It is never fed
  // to the slicer's preferred-unit sequence or included in source coverage.
  const string PriorLine = "x\n";
  const int MaximumOpener = 128;

  internal int SyntheticBytes => Opener.Length + PriorLine.Length;

  internal static TranscriptMarkdownFenceCheckpoint? Find(string source, int offset, MarkdownRenderData data) {
    for (var id = data.Contexts[0].FirstChild; id >= 0; id = data.Contexts[id].NextSibling) {
      var code = data.Contexts[id];
      if (code.Kind != MarkdownElementKind.Code || code.ValueCount == 0) continue;
      var start = CharacterOffset(source, code.Source.Start);
      if (source.AsSpan(0, start).Contains('[')) return null;
      if (!StartsLine(source, start) || source[start] is not ('`' or '~')) continue;
      var end = CompleteLineEnd(source, start);
      if (end < 0 || end - start > MaximumOpener) continue;
      var opener = source.AsSpan(start, end - start);
      if (opener.ContainsAnyExceptInRange('\0', '\x7f')) continue;
      return new(checked(offset + code.Source.Start), opener.ToString(), 0);
    }
    return null;
  }

  internal MarkdownRenderData Parse(string source, bool localImages, int offset, int extent) {
    var data = MarkdownParser.ParseProjection(string.Concat(Opener, PriorLine, source), localImages);
    var syntheticStart = SyntheticBytes;
    var codeId = data.Contexts[0].FirstChild;
    var code = data.Contexts[codeId];
    var priorLineId = code.FirstChild;
    var body = data.Contexts[priorLineId].NextSibling;
    if (body < 0)
      throw new InvalidOperationException("A resumed fence must retain at least one complete body line.");
    for (int id = body; id >= 0; id = data.Contexts[id].NextSibling)
      data.Contexts[id] = data.Contexts[id] with { Position = checked(data.Contexts[id].Position + Line - 1) };
    // Keep the group's piece extent for continuation flags, but arrange for
    // preferred code units to skip the synthetic prior line.
    data.Contexts[codeId] = code with { FirstChild = body, ChildCount = code.ChildCount - 1 };
    for (int index = 0; index < data.Contexts.Length; index++)
      data.Contexts[index] = data.Contexts[index] with { Source = Absolute(data.Contexts[index].Source) };
    for (int index = 0; index < data.Pieces.Length; index++)
      data.Pieces[index] = data.Pieces[index] with { Source = Absolute(data.Pieces[index].Source) };
    return data with { SourceUtf8Bytes = extent };

    MarkdownSourceRange Absolute(MarkdownSourceRange range) => new(AbsolutePosition(range.Start), AbsolutePosition(range.End));
    int AbsolutePosition(int position) => position <= Opener.Length ? checked(Start + position)
        : checked(offset + Math.Max(0, position - syntheticStart));
  }

  internal int ClosingCut(string source, int offset, MarkdownRenderData data, int dataOffset) {
    for (var id = data.Contexts[0].FirstChild; id >= 0; id = data.Contexts[id].NextSibling) {
      var code = data.Contexts[id];
      if (code.Kind != MarkdownElementKind.Code || code.Source.Start + dataOffset != Start) continue;
      var end = code.Source.End + dataOffset;
      // An open Markdig fence ends at its opener, not the last body line.
      if (end <= Start + Opener.Length || end <= offset) return -1;
      var at = CharacterOffset(source, end - offset);
      return CompleteLineEnd(source, at);
    }
    return -1;
  }

  internal bool IsBlock(TranscriptMarkdownBlock block) => block.Contexts.Count > 0
      && block.Contexts[0].Kind == MarkdownElementKind.Code && block.Contexts[0].SourceStart == Start;

  internal static bool TryBodyCut(TranscriptMarkdownBlock block, string source, int offset, out int cut, out int line) {
    cut = -1;
    line = -1;
    if (block.Contexts.Count < 2 || block.Contexts[1] is not { Kind: MarkdownElementKind.CodeLine } first
        || first.Flags.HasFlag(TranscriptMarkdownContextState.ContinuesBefore) || first.Position < 1
        || first.SourceStart < offset)
      return false;
    var start = CharacterOffset(source, first.SourceStart - offset);
    // A greedy cut is stable only after a whole unchanged body unit proves
    // it will not fit in the preceding block. A partial line can disappear
    // by turning into a closer, changing that preceding block's end and flags.
    if (!StartsLine(source, start) || CompleteLineEnd(source, start) < 0) return false;
    cut = start;
    line = first.Position;
    return true;
  }

  static bool StartsLine(string source, int at) => at == 0 || source[at - 1] == '\n'
      || (source[at - 1] == '\r' && (at == source.Length || source[at] != '\n'));

  // A final CR may be the first half of CRLF, changing exact source mapping.
  static int CompleteLineEnd(string source, int start) {
    var length = source.AsSpan(start).IndexOfAny('\r', '\n');
    if (length < 0) return -1;
    var end = start + length + 1;
    if (source[end - 1] == '\n') return end;
    if (end == source.Length) return -1;
    return source[end] == '\n' ? end + 1 : end;
  }

  static int CharacterOffset(string source, int utf8Offset) {
    int index = 0, bytes = 0;
    while (bytes < utf8Offset && index < source.Length) {
      var value = source[index++];
      if (char.IsHighSurrogate(value)) {
        index++;
        bytes += 4;
      } else {
        bytes += value switch { < '\x80' => 1, < '\x800' => 2, _ => 3 };
      }
    }
    if (bytes != utf8Offset) throw new InvalidOperationException("A Markdown checkpoint must align to a Unicode scalar.");
    return index;
  }
}
