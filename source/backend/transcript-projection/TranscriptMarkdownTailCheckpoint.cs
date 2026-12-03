using Urd.Core.MarkdownRendering;

namespace Urd.Core.TranscriptProjection;

internal static class TranscriptMarkdownTailCheckpoint {
  internal static (int Count, int Cut) Find(string source, int offset, MarkdownRenderData data,
      TranscriptMarkdownBlock[] blocks, int dependencyBarrier) {
    if (blocks.Length < 2) return default;
    var seams = ClosedRootSeams(source, data, dependencyBarrier);
    if (seams.Count == 0) return default;
    var result = (Count: 0, Cut: 0);
    var previousEnd = -1;
    var previousStart = -1;
    for (var index = 0; index < blocks.Length; index++) {
      var block = blocks[index];
      // The first retained block must start with the whole top-level unit. A
      // cut inside a greedy slice or a single oversized unit resets packing.
      if (index > 0 && previousEnd <= block.Source.Start && previousStart < block.Source.Start
          && block.Contexts.Count > 0 && block.Contexts[0].SourceStart == block.Source.Start
          && !block.Contexts[0].Flags.HasFlag(TranscriptMarkdownContextState.ContinuesBefore)
          && seams.TryGetValue(block.Source.Start - offset, out var cut))
        result = (index, cut);
      previousEnd = Math.Max(previousEnd, block.Source.End);
      previousStart = Math.Max(previousStart, block.Source.Start);
    }
    return result;
  }

  static Dictionary<int, int> ClosedRootSeams(string source, MarkdownRenderData data, int limit) {
    var seams = new Dictionary<int, int>();
    var position = new SourcePosition();
    var previous = (Bytes: 0, Chars: 0);
    for (var id = data.Contexts[0].FirstChild; id >= 0; id = data.Contexts[id].NextSibling) {
      var root = data.Contexts[id];
      var start = root.Source.Start;
      if (start <= position.Bytes) continue;
      position.Advance(source, start);
      var body = position.Chars;
      var at = IndentedLineStart(source, body);
      if (at > limit) break;
      // The actual parser must have opened a new root after a physical blank
      // line, or at a standalone ATX heading/thematic break that interrupts
      // the preceding block. A pipe table may instead be formed inside one
      // paragraph by the inline pass, so a sibling alone is not evidence.
      if (at < 0 || body == source.Length
          || !(FollowsBlankLine(source, at) || Standalone(root.Kind, source[body])) || CompleteLineEnd(source, body) < 0)
        continue;
      // The later root is evidence that the previous retained root can no
      // longer change. Even a currently overflowing unit is not a packing
      // boundary until that unit's size is stable (setext, GFM, etc.).
      if (previous.Chars > 0) seams.Add(previous.Bytes, previous.Chars);
      previous = (start, at);
    }
    return seams;
  }

  internal static bool Standalone(MarkdownElementKind kind, char opener) => kind == MarkdownElementKind.ThematicBreak
      || (kind == MarkdownElementKind.Heading && opener == '#');

  internal static bool FollowsBlankLine(string source, int start) {
    if (start == 0) return false;
    var end = PreviousLineEnd(source, start);
    while (end > 0 && source[end - 1] is ' ' or '\t') end--;
    return end == 0 || source[end - 1] is '\r' or '\n';
  }

  static int PreviousLineEnd(string source, int start) =>
    start >= 2 && source[start - 2] == '\r' && source[start - 1] == '\n' ? start - 2 : start - 1;

  internal static bool StartsLine(string source, int at) => at == 0 || source[at - 1] == '\n'
      || (source[at - 1] == '\r' && (at == source.Length || source[at] != '\n'));

  internal static int IndentedLineStart(string source, int body) {
    int at = body;
    while (at > 0 && source[at - 1] is ' ' or '\t') at--;
    return StartsLine(source, at) ? at : -1;
  }

  // A final CR can still become CRLF and change exact source mappings.
  internal static int CompleteLineEnd(string source, int start) {
    var length = source.AsSpan(start).IndexOfAny('\r', '\n');
    if (length < 0) return -1;
    var end = start + length + 1;
    if (source[end - 1] == '\n') return end;
    if (end == source.Length) return -1;
    return source[end] == '\n' ? end + 1 : end;
  }

  internal static int CharacterOffset(string source, int utf8Offset) {
    var position = new SourcePosition();
    position.Advance(source, utf8Offset);
    return position.Chars;
  }

  internal struct SourcePosition {
    internal int Chars { get; private set; }
    internal int Bytes { get; private set; }

    internal void Advance(string source, int target) {
      while (Bytes < target && Chars < source.Length) AdvanceScalar(source);
      if (Bytes != target) throw new InvalidOperationException("A Markdown checkpoint must align to a Unicode scalar.");
    }

    internal void AdvanceToCharacter(string source, int target) {
      while (Chars < target) AdvanceScalar(source);
    }

    void AdvanceScalar(string source) {
      var value = source[Chars++];
      if (char.IsHighSurrogate(value)) {
        Chars++;
        Bytes += 4;
      } else {
        Bytes += value switch { < '\x80' => 1, < '\x800' => 2, _ => 3 };
      }
    }
  }
}
