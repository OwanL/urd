using Urd.Core.MarkdownRendering;
using static Urd.Core.TranscriptProjection.TranscriptMarkdownTailCheckpoint;

namespace Urd.Core.TranscriptProjection;

// A checkpoint cannot discard either a possible definition or a possible use
// unless it can carry definitions and invalidate settled blocks. A narrow set
// of ranges proved by Markdig cannot introduce either dependency.
internal static class TranscriptMarkdownReferenceGate {
  internal static int FindBarrier(string source, MarkdownRenderData data, int sourceOffset = 0,
      MarkdownSourceRange[]? coverage = null) {
    var bracket = source.IndexOf('[');
    if (bracket < 0) return source.Length;
    var position = new SourcePosition();
    position.AdvanceToCharacter(source, bracket);
    int covered = 0;
    if (!SkipCovered()) return source.Length;
    foreach (var context in data.Contexts) {
      if (context.Kind is not (MarkdownElementKind.Code or MarkdownElementKind.Html or MarkdownElementKind.InlineCode
          or MarkdownElementKind.Link or MarkdownElementKind.Image)) continue;
      var start = context.Source.Start - sourceOffset;
      var end = context.Source.End - sourceOffset;
      if (end <= position.Bytes) continue;
      if (start > position.Bytes) break;
      var range = position;
      range.Advance(source, end);
      if (context.Kind is MarkdownElementKind.Link or MarkdownElementKind.Image) {
        // A rendered reference link is also a Link context. Ignore only a
        // simple direct link opener, not a nested label or a URL containing
        // more brackets. A closed block is still required to make this stable.
        var syntax = source.AsSpan(bracket, range.Chars - bracket);
        var close = syntax.IndexOf(']');
        if (close < 1 || close + 1 >= syntax.Length || syntax[close + 1] != '(' || syntax[^1] != ')'
            || syntax[1..].Contains('[')) break;
      }
      bracket = source.IndexOf('[', range.Chars);
      if (bracket < 0) return source.Length;
      position = range;
      position.AdvanceToCharacter(source, bracket);
      if (!SkipCovered()) return source.Length;
    }
    return bracket;

    bool SkipCovered() {
      if (coverage is null) return true;
      while (covered < coverage.Length && coverage[covered].Start <= position.Bytes) {
        int end = coverage[covered++].End;
        if (end <= position.Bytes) continue;
        position.Advance(source, end);
        bracket = source.IndexOf('[', position.Chars);
        if (bracket < 0) return false;
        position.AdvanceToCharacter(source, bracket);
      }
      return true;
    }
  }
}
