using System.Text;
using Urd.Core.MarkdownRendering;
using static Urd.Core.TranscriptProjection.TranscriptMarkdownTailCheckpoint;

namespace Urd.Core.TranscriptProjection;

// Replay a bounded fence opener and retain Markdig's exact info/arguments.
// Explicit quote ancestry can be replayed; list state cannot.
internal sealed record TranscriptMarkdownFenceCheckpoint(int Start, string Opener, int Line) {
  // Keep one hidden code line in the piece extents so the fence and its quotes
  // are continuations, without sending that line to preferred-unit traversal.
  const string PriorLine = "x\n";
  const int MaximumOpenerBytes = 8 * 1024;
  // Exactly one parser atom keeps the retained part aligned without replaying
  // any real prefix. It also prevents a suffix from looking like a closer.
  static readonly string PriorFragment = new('x', MarkdownParser.FragmentChars);
  int[] QuoteStarts { get; init; } = [];
  int PrefixLength { get; init; }
  int OpenerBytes { get; init; }
  int AnchorOccurrences { get; init; }
  LineFragment? Fragment { get; init; }

  internal int SyntheticBytes => OpenerBytes + PrefixLength + PriorLine.Length + (Fragment is null ? 0 : PriorFragment.Length);
  // A future tab-expanded code line may still create a block at the opener.
  internal int SeekBarrier => QuoteStarts.Length == 0 ? int.MaxValue : Start;

  internal static TranscriptMarkdownFenceCheckpoint? Find(string source, int offset, MarkdownRenderData data) {
    var firstBracket = source.IndexOf('[');
    for (var id = data.Contexts[0].FirstChild; id >= 0; id = data.Contexts[id].NextSibling) {
      if (OpenerAt(data.Contexts[id], []) is { } top) return top;
    }
    TranscriptMarkdownFenceCheckpoint? best = null;
    var largest = 0;
    WalkQuotes(0, []);
    return best;

    void WalkQuotes(int parent, int[] origins) {
      for (var id = data.Contexts[parent].FirstChild; id >= 0; id = data.Contexts[id].NextSibling) {
        var context = data.Contexts[id];
        if (context.Kind == MarkdownElementKind.Quote) {
          WalkQuotes(id, [.. origins, checked(offset + context.Source.Start)]);
        } else if (origins.Length > 0 && context.ChildCount > largest && OpenerAt(context, origins) is { } candidate) {
          best = candidate;
          largest = context.ChildCount;
        }
      }
    }

    TranscriptMarkdownFenceCheckpoint? OpenerAt(MarkdownRenderContext code, int[] origins) {
      if (code.Kind != MarkdownElementKind.Code || code.ValueCount == 0) return null;
      var start = CharacterOffset(source, code.Source.Start);
      if (start >= source.Length || (firstBracket >= 0 && firstBracket < start) || source[start] is not ('`' or '~')) return null;
      var opening = origins.Length == 0 ? start : LineStart(source, start);
      var prefix = source.AsSpan(opening, start - opening);
      if (!StartsLine(source, opening) || !IsQuotePrefix(prefix, origins.Length)) return null;
      var end = CompleteLineEnd(source, start);
      if (end < 0 || end - opening > MaximumOpenerBytes) return null;
      var opener = source.AsSpan(opening, end - opening);
      int bytes = Encoding.UTF8.GetByteCount(opener);
      return bytes > MaximumOpenerBytes ? null : new(checked(offset + code.Source.Start), opener.ToString(), 0) {
        QuoteStarts = origins, PrefixLength = prefix.Length, OpenerBytes = bytes
      };
    }
  }

  internal MarkdownRenderData Parse(string source, bool localImages, int offset, int extent) {
    var replay = Fragment is null
        ? string.Concat(Opener, Opener.AsSpan(0, PrefixLength), PriorLine, source)
        : string.Concat(Opener, PriorLine, PriorFragment, source);
    var data = MarkdownParser.ParseProjection(replay, localImages);
    var syntheticStart = SyntheticBytes;
    var codeId = data.Contexts[0].FirstChild;
    for (var depth = 0; depth < QuoteStarts.Length; depth++)
      codeId = data.Contexts[codeId].FirstChild;
    var code = data.Contexts[codeId];
    var priorLineId = code.FirstChild;
    var body = data.Contexts[priorLineId].NextSibling;
    if (body < 0)
      throw new InvalidOperationException("A resumed fence must retain at least one complete body line.");
    for (var id = body; id >= 0; id = data.Contexts[id].NextSibling)
      data.Contexts[id] = data.Contexts[id] with { Position = checked(data.Contexts[id].Position + Line - 1) };
    data.Contexts[codeId] = code with { FirstChild = body, ChildCount = code.ChildCount - 1 };
    for (var index = 0; index < data.Contexts.Length; index++)
      data.Contexts[index] = data.Contexts[index] with { Source = Absolute(data.Contexts[index].Source) };
    if (Fragment is { } fragment) RestoreLineFragment(data, body, fragment);
    var quoteId = code.Parent;
    for (var depth = QuoteStarts.Length - 1; depth >= 0; depth--) {
      var quote = data.Contexts[quoteId];
      data.Contexts[quoteId] = quote with { Source = new(QuoteStarts[depth], quote.Source.End) };
      quoteId = quote.Parent;
    }
    for (var index = 0; index < data.Pieces.Length; index++)
      data.Pieces[index] = data.Pieces[index] with { Source = Absolute(data.Pieces[index].Source) };
    return data with {
      SourceUtf8Bytes = extent,
      PriorContentContexts = Fragment is null ? [codeId] : [codeId, body],
      PriorAnchorOccurrences = AnchorOccurrences > 0 ? (Start, AnchorOccurrences) : null
    };

    MarkdownSourceRange Absolute(MarkdownSourceRange range) => new(AbsolutePosition(range.Start), AbsolutePosition(range.End));
    int AbsolutePosition(int position) => position <= OpenerBytes ? checked(Start - PrefixLength + position)
        : checked(offset + Math.Max(0, position - syntheticStart));
  }

  static void RestoreLineFragment(MarkdownRenderData data, int body, LineFragment fragment) {
    var line = data.Contexts[body];
    var first = line.FirstPiece + 1;
    var newline = line.FirstPiece + line.PieceCount - 1;
    // Preserve the line origin and piece ordinals. The separate newline atom
    // keeps its own part 0.
    for (int index = first; index < newline; index++)
      data.Pieces[index] = data.Pieces[index] with { Part = data.Pieces[index].Part + fragment.Part - 1 };
    data.Contexts[body] = line with {
      Source = new(fragment.Start, line.Source.End), FirstPiece = first, PieceCount = line.PieceCount - 1
    };
  }

  internal int ClosingCut(string source, int offset, MarkdownRenderData data, int dataOffset) {
    if (QuoteStarts.Length > 0) {
      // The closer does not flush a slice inside quotes. Other quoted blocks
      // (including lazy paragraphs) can still share the fence's last slice.
      var quote = FindChild(data, 0, MarkdownElementKind.Quote, QuoteStarts[0] - dataOffset);
      if (quote < 0) return -1;
      var next = data.Contexts[quote].NextSibling;
      if (next < 0) return -1;
      var bytes = checked(data.Contexts[next].Source.Start + dataOffset - offset);
      if (bytes <= 0) return -1;
      var cut = CharacterOffset(source, bytes);
      return StartsLine(source, cut) && CompleteLineEnd(source, cut) >= 0 ? cut : -1;
    }
    var id = FindChild(data, 0, MarkdownElementKind.Code, Start - dataOffset);
    if (id < 0) return -1;
    var end = data.Contexts[id].Source.End + dataOffset;
    // An open Markdig fence ends at its opener, not the last body line.
    if (end <= Start + OpenerBytes || end <= offset) return -1;
    var at = CharacterOffset(source, end - offset);
    return CompleteLineEnd(source, at);
  }

  internal bool CanCutBody(MarkdownRenderData data, int dataOffset) {
    if (QuoteStarts.Length == 0) return true;
    var parent = 0;
    foreach (var origin in QuoteStarts) {
      parent = FindChild(data, parent, MarkdownElementKind.Quote, origin - dataOffset);
      if (parent < 0) return false;
    }
    var code = FindChild(data, parent, MarkdownElementKind.Code, Start - dataOffset);
    if (code < 0) return false;
    // Some tab expansions give a line the entire fence's range. Its end can
    // still change when the fence closes, so do not settle a slice containing it.
    for (var id = data.Contexts[code].FirstChild; id >= 0; id = data.Contexts[id].NextSibling) {
      if (data.Contexts[id].Source.Start == Start - dataOffset) return false;
    }
    return true;
  }

  internal bool IsBlock(TranscriptMarkdownBlock block) => block.Contexts.Count > 0
      && (QuoteStarts.Length == 0
        ? block.Contexts[0].Kind == MarkdownElementKind.Code && block.Contexts[0].SourceStart == Start
        : block.Contexts[0].Kind == MarkdownElementKind.Quote && block.Contexts[0].SourceStart == QuoteStarts[0]);

  internal bool TryBodyCut(TranscriptMarkdownBlock previous, TranscriptMarkdownBlock block, string source, int offset,
      out int cut, out int line, out LineFragment? fragment) {
    cut = -1;
    line = -1;
    fragment = null;
    var depth = QuoteStarts.Length;
    if (block.Contexts.Count < depth + 2 || block.Contexts[depth + 1] is not { Kind: MarkdownElementKind.CodeLine } first)
      return false;
    for (var index = 0; index < depth; index++) {
      var quote = block.Contexts[index];
      if (quote.Kind != MarkdownElementKind.Quote || quote.SourceStart != QuoteStarts[index] || quote.Parent != index)
        return false;
    }
    var code = block.Contexts[depth];
    if (code.Kind != MarkdownElementKind.Code || code.SourceStart != Start || code.Parent != depth || first.Parent != depth + 1)
      return false;
    if (first.Flags.HasFlag(TranscriptMarkdownContextState.ContinuesBefore)) {
      // A NUL appended to an unfinished line can change all of its exact
      // piece mappings to containing ranges; a final CR can become CRLF.
      if (depth != 0 || block.Text.Count == 0 || block.Text[0] is not {
          Context: 2, Part: > 0, Mapping: MarkdownSourceMapping.Exact
        } text || text.Source.Start != block.Source.Start || text.Source.Start <= offset) return false;
      cut = CharacterOffset(source, text.Source.Start - offset);
      if (CompleteLineEnd(source, cut) < 0) return false;
      line = first.Position;
      fragment = new(first.SourceStart, text.Part);
      return true;
    }
    if (first.Position < 1 || first.SourceStart < offset) return false;
    if (depth > 0 && (block.Source.Start != first.SourceStart || previous.Source.Start >= block.Source.Start
        || previous.Source.End > block.Source.Start)) return false;
    var start = CharacterOffset(source, first.SourceStart - offset);
    var opening = depth == 0 ? start : LineStart(source, start);
    // A greedy cut is stable only after a whole unchanged body unit proves it
    // will not fit in the preceding block. Replay all real quote markers.
    if (!StartsLine(source, opening) || !IsQuotePrefix(source.AsSpan(opening, start - opening), depth)
        || CompleteLineEnd(source, start) < 0) return false;
    cut = opening;
    line = first.Position;
    return true;
  }

  internal TranscriptMarkdownFenceCheckpoint Resume(int line, LineFragment? fragment, ReadOnlySpan<TranscriptMarkdownBlock> settled) {
    var occurrences = AnchorOccurrences;
    if (QuoteStarts.Length > 0) {
      foreach (var block in settled) {
        if (block.Source.Start == Start) occurrences++;
      }
    }
    return this with { Line = line, Fragment = fragment, AnchorOccurrences = occurrences };
  }

  static int FindChild(MarkdownRenderData data, int parent, MarkdownElementKind kind, int start) {
    for (var id = data.Contexts[parent].FirstChild; id >= 0; id = data.Contexts[id].NextSibling) {
      if (data.Contexts[id].Kind == kind && data.Contexts[id].Source.Start == start) return id;
    }
    return -1;
  }

  static bool IsQuotePrefix(ReadOnlySpan<char> prefix, int depth) {
    foreach (var ch in prefix) {
      if (ch == '>') depth--;
      else if (ch != ' ') return false;
    }
    return depth == 0;
  }

  internal readonly record struct LineFragment(int Start, int Part);

  static int LineStart(string source, int start) {
    while (start > 0 && !StartsLine(source, start)) start--;
    return start;
  }
}
