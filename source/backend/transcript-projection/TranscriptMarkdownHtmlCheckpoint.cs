using System.Text;
using Urd.Core.MarkdownRendering;
using static Urd.Core.TranscriptProjection.TranscriptMarkdownTailCheckpoint;

namespace Urd.Core.TranscriptProjection;

// A recognized top-level literal HTML opener restores the Markdig block's
// termination rule. The opener is replayed only for block parsing, not output.
internal sealed class TranscriptMarkdownHtmlCheckpoint(int start, string opener, int originalOpenerBytes) {
  const int MaximumOpenerBytes = 1024;

  internal int SyntheticBytes { get; } = Encoding.UTF8.GetByteCount(opener);

  // A type-7 opener needs the complete physical tag line. The bounded
  // paragraph probe cannot prove prose if it sees only part of that tag.
  internal static bool CouldBeUnprovedOpener(ReadOnlySpan<char> probe) {
    int start = probe.IndexOfAnyExcept(' ', '\t', '>');
    if (start < 0 || probe[start] != '<') return false;
    var tag = probe[(start + 1)..];
    if (tag.StartsWith("/", StringComparison.Ordinal)) tag = tag[1..];
    return !tag.IsEmpty && char.IsAsciiLetter(tag[0]) && !tag.ContainsAny('\r', '\n');
  }

  internal static TranscriptMarkdownHtmlCheckpoint? Find(string source, int offset, MarkdownRenderData data) {
    var id = data.Contexts[0].FirstChild;
    if (id < 0) return null;
    while (data.Contexts[id].NextSibling is var next and >= 0) id = next;
    var html = data.Contexts[id];
    if (html.Kind != MarkdownElementKind.Html) return null;
    var at = CharacterOffset(source, html.Source.Start);
    if (!StartsLine(source, at) || at == source.Length || source[at] != '<') return null;
    var end = CompleteLineEnd(source, at);
    if (end < 0) return null;
    var head = source.AsSpan(at, end - at);
    var bytes = Encoding.UTF8.GetByteCount(head);
    var opener = bytes <= MaximumOpenerBytes ? head.ToString() : CompactOpener(head);
    return opener is null ? null : new(checked(offset + html.Source.Start), opener, bytes);
  }

  // Only replace openers whose termination rule is independent of the rest of
  // the opening line. The parser already recognized the original as HTML; a
  // terminator on that line makes replay as an open block unsafe.
  static string? CompactOpener(ReadOnlySpan<char> head) {
    if (head.StartsWith("<!--", StringComparison.Ordinal))
      return head.Contains("-->", StringComparison.Ordinal) ? null : "<!--\n";
    if (head.StartsWith("<![CDATA[", StringComparison.Ordinal))
      return head.Contains("]]>", StringComparison.Ordinal) ? null : "<![CDATA[\n";
    if (head.StartsWith("<?", StringComparison.Ordinal))
      return head.Contains("?>", StringComparison.Ordinal) ? null : "<?\n";
    if (head[1] == '!' && char.IsAsciiLetter(head[2]))
      return head.Contains('>') ? null : "<!A\n";
    if (StartsRawTag(head, "<script") || StartsRawTag(head, "<style")
        || StartsRawTag(head, "<pre") || StartsRawTag(head, "<textarea")) {
      // Markdig terminates this type at any of the four end tags, even one
      // whose name does not match the opener.
      return head.Contains("</script>", StringComparison.OrdinalIgnoreCase)
          || head.Contains("</style>", StringComparison.OrdinalIgnoreCase)
          || head.Contains("</pre>", StringComparison.OrdinalIgnoreCase)
          || head.Contains("</textarea>", StringComparison.OrdinalIgnoreCase) ? null : "<script>\n";
    }
    // The remaining, already recognized HTML types both terminate on a blank
    // line. Whether they can interrupt a paragraph matters only at opening.
    return "<div>\n";
  }

  static bool StartsRawTag(ReadOnlySpan<char> head, string tag) =>
      head.StartsWith(tag, StringComparison.OrdinalIgnoreCase) && head[tag.Length] is '>' or ' ' or '\t' or '\r' or '\n';

  internal MarkdownRenderData Parse(string source, int offset, int extent, bool localImages, CancellationToken cancellation) {
    var data = MarkdownParser.ParseProjection(string.Concat(opener, source), localImages, cancellation);
    var id = data.Contexts[0].FirstChild;
    if (id < 0 || data.Contexts[id] is not { Kind: MarkdownElementKind.Html } html)
      throw new InvalidOperationException("A resumed HTML block must preserve its opener.");
    var first = html.FirstPiece;
    var end = first + html.PieceCount;
    while (first < end && data.Pieces[first].Source.Start < SyntheticBytes) first++;
    if (first == end)
      throw new InvalidOperationException("A resumed HTML block must retain a complete body line.");
    for (var index = 0; index < data.Contexts.Length; index++)
      data.Contexts[index] = data.Contexts[index] with { Source = Absolute(data.Contexts[index].Source) };
    for (var index = first; index < data.Pieces.Length; index++)
      data.Pieces[index] = data.Pieces[index] with { Source = Absolute(data.Pieces[index].Source) };
    data.Contexts[id] = html with { Source = new(start, Absolute(html.Source).End), FirstPiece = first, PieceCount = end - first };
    return data with { SourceUtf8Bytes = extent, PriorContentContexts = [id] };

    MarkdownSourceRange Absolute(MarkdownSourceRange range) => new(Shift(range.Start), Shift(range.End));
    int Shift(int position) => checked(offset + Math.Max(0, position - SyntheticBytes));
  }

  internal bool IsBlock(TranscriptMarkdownBlock block) => block.Contexts.Count > 0
      && block.Contexts[0].Kind == MarkdownElementKind.Html && block.Contexts[0].SourceStart == start;

  internal int ClosingCut(string source, int offset, MarkdownRenderData data, int dataOffset) {
    for (var id = data.Contexts[0].FirstChild; id >= 0; id = data.Contexts[id].NextSibling) {
      var html = data.Contexts[id];
      if (html.Kind != MarkdownElementKind.Html || html.Source.Start + dataOffset != start || html.NextSibling < 0)
        continue;
      var next = data.Contexts[html.NextSibling].Source.Start + dataOffset - offset;
      if (next <= 0) return -1;
      var at = CharacterOffset(source, next);
      return StartsLine(source, at) && CompleteLineEnd(source, at) >= 0 ? at : -1;
    }
    return -1;
  }

  internal int BodyCut(TranscriptMarkdownBlock block, string source, int offset) {
    if (!IsBlock(block) || block.Text.Count == 0 || block.Text[0] is not { Kind: MarkdownTextKind.Literal, Part: 0 } line
        || line.Source.Start != block.Source.Start || line.Source.Start <= offset
        || line.Source.Start < start + originalOpenerBytes) return -1;
    var at = CharacterOffset(source, line.Source.Start - offset);
    return StartsLine(source, at) && CompleteLineEnd(source, at) >= 0 ? at : -1;
  }
}
