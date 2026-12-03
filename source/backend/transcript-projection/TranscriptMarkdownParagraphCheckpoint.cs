using System.Text;
using Urd.Core.MarkdownRendering;

namespace Urd.Core.TranscriptProjection;

// A forced paragraph cut is chosen from source, before inspecting render records.
// A synthetic word (with its explicit quote ancestry) resumes the physical line.
internal sealed record TranscriptMarkdownParagraphCheckpoint(int Start, int FirstOrder, int[] Origins, string Prefix,
    bool LineHasPipe = false, bool Replaying = false) {
  internal const int SourceBudget = 8 * 1024;
  internal const int LookaheadChars = 128;

  internal static (int Chars, int Bytes, int ProbeChars) FindBoundary(string source, int start) {
    if (source.Length - start <= SourceBudget / 3) return default;
    var lastWord = (Chars: 0, Bytes: 0);
    var lastScalar = (Chars: 0, Bytes: 0);
    int bytes = 0;
    bool markerPrefix = TranscriptMarkdownTailCheckpoint.StartsLine(source, start);
    Rune previous = default;
    for (var at = start; at < source.Length;) {
      var rune = Rune.GetRuneAt(source, at);
      // Leave whitespace on the right, including hard-break spaces and CRLF.
      // A backslash may escape the newline. A quote marker separated from
      // its body would create a false blank line and drop the mapped break.
      if (bytes >= SourceBudget / 2 && !markerPrefix) {
        if (Rune.IsWhiteSpace(rune) && !Rune.IsWhiteSpace(previous) && previous.Value != '\\')
          lastWord = (at - start, bytes);
        else if (CanSplitLiteral(previous, rune))
          lastScalar = (at - start, bytes);
      }
      if (bytes + rune.Utf8SequenceLength > SourceBudget) {
        int end = at + LookaheadChars;
        if (end >= source.Length) return default;
        if (char.IsLowSurrogate(source[end])) end++;
        var cut = lastWord.Chars > 0 ? lastWord : lastScalar;
        return (cut.Chars, cut.Bytes, end - start);
      }
      markerPrefix = rune.Value is '\r' or '\n' || (markerPrefix && rune.Value is '>' or ' ' or '\t');
      previous = rune;
      bytes += rune.Utf8SequenceLength;
      at += rune.Utf16SequenceLength;
    }
    return default;
  }

  static bool CanSplitLiteral(Rune previous, Rune next) => (IsBodyRune(previous) && IsBodyRune(next))
      || (previous.Value == '!' && next.Value == '!');

  // A literal scalar on both sides prevents the synthetic word or new EOF
  // from changing the flanking of a delimiter immediately beside the cut.
  static bool IsBodyRune(Rune rune) => !Rune.IsWhiteSpace(rune) && rune.Value is not
      ('\\' or '`' or '_' or '*' or '~' or '[' or ']' or '(' or ')' or '<' or '>' or '&' or '!' or '|');

  internal static (MarkdownRenderData? Data, TranscriptMarkdownParagraphCheckpoint? Checkpoint, int FollowingStart) ParseFragment(
      string source, int start, int length, int probeLength, TranscriptMarkdownParagraphCheckpoint? checkpoint,
      int sourceOffset, int firstOrder, bool localImages, CancellationToken cancellation) {
    string prefix = checkpoint?.Prefix ?? "";
    var probe = string.Concat(prefix, source.AsSpan(start, probeLength));
    var parsed = MarkdownParser.ParseProjection(probe, localImages, cancellation);
    int first = parsed.Contexts[0].FirstChild;
    var (leaf, depth) = LeadingParagraph(parsed, first);
    int boundary = prefix.Length + length;
    int bytes = Encoding.UTF8.GetByteCount(probe.AsSpan(0, boundary));
    var barrier = TranscriptMarkdownReferenceGate.FindBarrier(probe, parsed);
    if (checkpoint is { } previous && (depth != previous.Origins.Length || previous.NeedsRepair(probe[prefix.Length..], parsed)))
      return default;
    if (leaf < 0 || parsed.Contexts[leaf].Source.End <= bytes || barrier < boundary) {
      int following = FollowingParagraphStart(probe, parsed, first, bytes, barrier);
      return (null, null, following > 0 ? following - prefix.Length : 0);
    }
    var data = MarkdownParser.ParseProjection(string.Concat(prefix, source.AsSpan(start, length)), localImages, cancellation);
    var (root, fragmentDepth) = LeadingParagraph(data, data.Contexts[0].FirstChild);
    if (root < 0 || fragmentDepth != depth || !OnlyAncestors(data, root)) return default;
    var ancestors = Ancestors(data, root, depth);
    if (checkpoint is null) {
      var origins = ancestors.Select(id => data.Contexts[id].Source.Start + sourceOffset).ToArray();
      checkpoint = new(sourceOffset, firstOrder, origins, string.Concat(Enumerable.Repeat("> ", depth - 1)) + "x");
    } else {
      data = checkpoint.RemovePrefix(data, sourceOffset);
    }
    return (data with { FutureContentContexts = ancestors }, checkpoint, 0);
  }

  internal MarkdownRenderData ParseResumed(string input, bool localImages, CancellationToken cancellation) =>
      MarkdownParser.ParseProjection(string.Concat(Prefix, input), localImages, cancellation);

  internal bool NeedsRepair(string input, MarkdownRenderData prefixed) {
    var (leaf, depth) = LeadingParagraph(prefixed, prefixed.Contexts[0].FirstChild);
    if (leaf < 0 || depth != Origins.Length) return true;
    // A resumed physical line may have omitted one or more header cells. A
    // delimiter then need not be recognized as a table in the prefixed parse.
    return LineHasPipe && CouldStartDelimiter(input, depth > 1);
  }

  // A preceding root can be discarded with the same source-anchored packing
  // seam, but only when the parser actually opened a new independent block.
  static int FollowingParagraphStart(string probe, MarkdownRenderData data, int first, int boundary, int barrier) {
    if (first < 0) return 0;
    for (int id = data.Contexts[first].NextSibling; id >= 0; id = data.Contexts[id].NextSibling) {
      int start = data.Contexts[id].Source.Start;
      if (start >= boundary) break;
      var (leaf, _) = LeadingParagraph(data, id);
      if (leaf < 0 || data.Contexts[leaf].Source.End <= boundary) continue;
      int at = TranscriptMarkdownTailCheckpoint.CharacterOffset(probe, start);
      while (at > 0 && probe[at - 1] is ' ' or '\t') at--;
      if (at > 0 && at <= barrier && TranscriptMarkdownTailCheckpoint.StartsLine(probe, at)
          && TranscriptMarkdownTailCheckpoint.FollowsBlankLine(probe, at)) return at;
    }
    return 0;
  }

  static (int Leaf, int Depth) LeadingParagraph(MarkdownRenderData data, int leaf) {
    int depth = 1;
    for (; leaf >= 0 && data.Contexts[leaf].Kind == MarkdownElementKind.Quote; leaf = data.Contexts[leaf].FirstChild)
      depth++;
    return (leaf >= 0 && data.Contexts[leaf].Kind == MarkdownElementKind.Paragraph ? leaf : -1, depth);
  }

  static bool OnlyAncestors(MarkdownRenderData data, int leaf) {
    for (int id = leaf; id > 0; id = data.Contexts[id].Parent)
      if (data.Contexts[id].NextSibling >= 0) return false;
    return true;
  }

  static int[] Ancestors(MarkdownRenderData data, int leaf, int depth) {
    var path = new int[depth];
    for (int i = depth - 1, id = leaf; i >= 0; i--, id = data.Contexts[id].Parent)
      path[i] = id;
    return path;
  }

  static bool CouldStartDelimiter(string input, bool quoted) {
    var lines = input.AsSpan();
    int end = lines.IndexOfAny('\r', '\n');
    if (end < 0) return false;
    end += lines[end] == '\r' && end + 1 < lines.Length && lines[end + 1] == '\n' ? 2 : 1;
    lines = lines[end..];
    var delimiterEnd = lines.IndexOfAny('\r', '\n');
    if (delimiterEnd >= 0) lines = lines[..delimiterEnd];
    return lines.Contains('-') && lines.IndexOfAnyExcept(quoted ? "-:|> \t" : "-:| \t") < 0;
  }

  internal TranscriptMarkdownParagraphCheckpoint Advance(ReadOnlySpan<char> text) {
    int newline = text.LastIndexOfAny('\r', '\n');
    return this with { LineHasPipe = (newline < 0 && LineHasPipe) || text[(newline + 1)..].Contains('|') };
  }

  internal MarkdownRenderData RemovePrefix(MarkdownRenderData data, int sourceOffset) {
    // The leading word is synthetic. It is always standalone text or the
    // first character of the first literal; it has no source coordinate.
    var (root, depth) = LeadingParagraph(data, data.Contexts[0].FirstChild);
    var ancestors = Ancestors(data, root, depth);
    int prefixLength = Prefix.Length;
    var first = data.Pieces[0];
    if (first.Context != root || first.Kind != MarkdownTextKind.Text || first.Source.Start != prefixLength - 1
        || !first.Text.StartsWith('x'))
      throw new InvalidDataException("The continued paragraph lost its synthetic inline prefix.");
    bool remove = first.Text.Length == 1;
    var pieces = new MarkdownTextPiece[data.Pieces.Length - (remove ? 1 : 0)];
    if (!remove) pieces[0] = first with { Text = first.Text[1..], Source = Shift(first.Source, prefixLength) };
    for (int id = 1; id < data.Pieces.Length; id++) {
      var piece = data.Pieces[id];
      int target = id - (remove ? 1 : 0);
      pieces[target] = piece with { Id = target, Source = Shift(piece.Source, prefixLength) };
    }
    var contexts = data.Contexts;
    for (int id = 0; id < contexts.Length; id++) {
      var context = contexts[id];
      var span = Shift(context.Source, prefixLength);
      int ancestor = Array.IndexOf(ancestors, id);
      if (ancestor >= 0) span = span with { Start = Origins[ancestor] - sourceOffset };
      contexts[id] = context with {
        Source = span,
        FirstPiece = remove ? Math.Max(0, context.FirstPiece - 1) : context.FirstPiece,
        PieceCount = remove && (id == 0 || ancestor >= 0) ? context.PieceCount - 1 : context.PieceCount
      };
    }
    return data with {
      SourceUtf8Bytes = data.SourceUtf8Bytes - prefixLength, Pieces = pieces,
      PriorContentContexts = ancestors, SeparateRoot = ancestors[0]
    };
  }

  static MarkdownSourceRange Shift(MarkdownSourceRange source, int prefixLength) =>
      new(Math.Max(0, source.Start - prefixLength), Math.Max(0, source.End - prefixLength));
}
