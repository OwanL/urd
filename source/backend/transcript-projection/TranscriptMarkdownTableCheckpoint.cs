using System.Text;
using Urd.Core.MarkdownRendering;
using static Urd.Core.TranscriptProjection.TranscriptMarkdownTailCheckpoint;

namespace Urd.Core.TranscriptProjection;

// Only a parser-recognized GFM table can open a checkpoint. Recreate its block
// context, then let Markdig parse the real rows, including all of their inlines.
// A plain quote chain is replayable; lists also carry mutable tightness and item
// state, so a table inside a list stays on the ordinary parse path.
internal sealed class TranscriptMarkdownTableCheckpoint(int start, int[] quoteStarts, string header, string shadow,
    string blank, int columns, int row, int paddedCells) {
  const int MaximumHeaderBytes = 1024;
  // Markdig's GFM RowParser stops taking rows after this many padded cells.
  const int PaddingLimit = 0x80000;
  readonly int headerBytes = Encoding.UTF8.GetByteCount(header);
  readonly int shadowBytes = Encoding.UTF8.GetByteCount(shadow);

  internal int SyntheticBytes => headerBytes + shadowBytes;

  internal static TranscriptMarkdownTableCheckpoint? Find(string source, int offset, MarkdownRenderData data) {
    var firstBracket = source.IndexOf('[');
    TranscriptMarkdownTableCheckpoint? result = null;
    var largest = 1;
    Walk(0, []);
    return result;

    void Walk(int parent, int[] quotes) {
      for (var id = data.Contexts[parent].FirstChild; id >= 0; id = data.Contexts[id].NextSibling) {
        var context = data.Contexts[id];
        if (context.Kind == MarkdownElementKind.Quote) {
          Walk(id, [.. quotes, checked(offset + context.Source.Start)]);
        } else if (context.Kind == MarkdownElementKind.Table && context.ChildCount > largest) {
          var at = CharacterOffset(source, context.Source.Start);
          var lineStart = LineStart(source, at);
          var delimiterStart = CompleteLineEnd(source, at);
          if (delimiterStart < 0) continue;
          var end = CompleteLineEnd(source, delimiterStart);
          if (end < 0 || end - lineStart > MaximumHeaderBytes || (firstBracket >= 0 && firstBracket < end)) continue;
          var opener = source[lineStart..end];
          if (Encoding.UTF8.GetByteCount(opener) > MaximumHeaderBytes) continue;
          var width = data.Contexts[context.FirstChild].ChildCount;
          if (width == 0) continue;
          var prefix = source[lineStart..at];
          var priorRow = string.Concat(prefix, "|", string.Concat(Enumerable.Repeat("x|", width)), "\n");
          var probe = MarkdownParser.ParseProjection(string.Concat(opener, priorRow), localImages: false);
          var table = OpenerTable(probe, quotes.Length);
          if (table < 0 || probe.Contexts[table].ChildCount != 2
              || probe.Contexts[probe.Contexts[table].FirstChild].ChildCount != width
              || probe.Contexts[table].Source.Start != Encoding.UTF8.GetByteCount(prefix)) continue;
          result = new(checked(offset + context.Source.Start), quotes, opener, priorRow, prefix + " \n", width, 0, 0);
          largest = context.ChildCount;
        }
      }
    }
  }

  internal MarkdownRenderData Parse(string source, bool localImages, int offset, int extent) {
    var data = MarkdownParser.ParseProjection(string.Concat(header, shadow, source), localImages);
    var tableId = OpenerTable(data, quoteStarts.Length);
    if (tableId < 0)
      throw new InvalidOperationException("A resumed table must preserve its opener.");
    var table = data.Contexts[tableId];
    var priorId = data.Contexts[table.FirstChild].NextSibling;
    var body = data.Contexts[priorId].NextSibling;
    if (body < 0)
      throw new InvalidOperationException("A resumed table must retain a complete body row.");

    // The shadow row has every column filled, so it changes no padding budget.
    // Normally the real suffix is far from the cap. If it crosses the original
    // cap, reparse with a non-rendering blank at the discovered interruption.
    var insertion = -1;
    var insertedBytes = 0;
    if (paddedCells + (long)source.Length * (columns - 1) > PaddingLimit) {
      var position = new RowSourcePosition();
      var padding = paddedCells;
      for (var id = body; id >= 0; id = data.Contexts[id].NextSibling) {
        var range = data.Contexts[id].Source;
        position.Advance(source, range.Start - SyntheticBytes);
        var rowStart = position.Chars;
        if (padding > PaddingLimit) {
          var cut = LineStart(source, rowStart);
          insertion = checked(SyntheticBytes + Encoding.UTF8.GetByteCount(source.AsSpan(0, cut)));
          insertedBytes = Encoding.UTF8.GetByteCount(blank);
          data = MarkdownParser.ParseProjection(string.Concat(header, shadow, source[..cut], blank + source[cut..]), localImages);
          tableId = OpenerTable(data, quoteStarts.Length);
          table = data.Contexts[tableId];
          priorId = data.Contexts[table.FirstChild].NextSibling;
          body = data.Contexts[priorId].NextSibling;
          break;
        }
        position.Advance(source, range.End - SyntheticBytes);
        padding += MissingCells(source.AsSpan(rowStart, position.Chars - rowStart), columns);
      }
    }

    for (var id = body; id >= 0; id = data.Contexts[id].NextSibling)
      data.Contexts[id] = data.Contexts[id] with { Position = checked(data.Contexts[id].Position + row - 2) };
    // Do not publish either synthetic row. Keep their piece extent for
    // continuation flags. GFM normalizes every real row to the header width,
    // so the first remaining row supplies the same table column detail.
    data.Contexts[tableId] = table with { FirstChild = body, ChildCount = table.ChildCount - 2 };
    for (var index = 0; index < data.Contexts.Length; index++) {
      var range = Absolute(data.Contexts[index].Source);
      if (index == tableId) range = new(start, range.End);
      data.Contexts[index] = data.Contexts[index] with { Source = range };
    }
    for (var index = 0; index < data.Pieces.Length; index++)
      data.Pieces[index] = data.Pieces[index] with { Source = Absolute(data.Pieces[index].Source) };
    var quote = data.Contexts[tableId].Parent;
    for (var index = quoteStarts.Length - 1; index >= 0; index--) {
      data.Contexts[quote] = data.Contexts[quote] with { Source = new(quoteStarts[index], data.Contexts[quote].Source.End) };
      quote = data.Contexts[quote].Parent;
    }
    data.Contexts[0] = data.Contexts[0] with { Source = new(0, extent) };
    return data with { SourceUtf8Bytes = extent };

    MarkdownSourceRange Absolute(MarkdownSourceRange range) => new(AbsolutePosition(range.Start), AbsolutePosition(range.End));
    int AbsolutePosition(int position) {
      if (insertion >= 0 && position > insertion) position = Math.Max(insertion, position - insertedBytes);
      return checked(offset + Math.Max(0, position - SyntheticBytes));
    }
  }

  // A closed top-level compound flushes independently of the suffix. A quoted
  // table can still share a slice with other lines of its quote; release only
  // when the actual parse has moved out of that top-level quote.
  internal int ClosingCut(string source, int offset, MarkdownRenderData data, int dataOffset) {
    var tableId = FindTable(data, dataOffset);
    if (tableId < 0) return -1;
    var cut = -1;
    if (quoteStarts.Length == 0) {
      var end = checked(data.Contexts[tableId].Source.End + dataOffset - offset);
      if (end <= 0 || end >= (long)data.SourceUtf8Bytes + dataOffset - offset) return -1;
      var at = CharacterOffset(source, end);
      cut = CompleteLineEnd(source, at);
    } else {
      var quote = tableId;
      while (data.Contexts[quote].Parent > 0) quote = data.Contexts[quote].Parent;
      var sibling = data.Contexts[quote].NextSibling;
      if (sibling >= 0) {
        var next = checked(data.Contexts[sibling].Source.Start + dataOffset - offset);
        if (next > 0) cut = CharacterOffset(source, next);
      }
    }
    return cut > 0 && cut < source.Length && StartsLine(source, cut) && CompleteLineEnd(source, cut) >= 0
        && !source.AsSpan(0, cut).Contains('[') ? cut : -1;
  }

  internal bool IsBlock(TranscriptMarkdownBlock block) => block.Contexts.Count > 0
      && (quoteStarts.Length == 0
        ? block.Contexts[0].Kind == MarkdownElementKind.Table && block.Contexts[0].SourceStart == start
        : block.Contexts[0].Kind == MarkdownElementKind.Quote && block.Contexts[0].SourceStart == quoteStarts[0]);

  internal (int Count, int Cut, TranscriptMarkdownTableCheckpoint Next) FindBodyCut(string source, int offset,
      MarkdownRenderData data, int dataOffset, TranscriptMarkdownBlock[] blocks) {
    var tableId = FindTable(data, dataOffset);
    var result = (Count: 0, Cut: 0, Next: this);
    if (tableId < 0) return result;
    var blockIndex = 0;
    var position = new RowSourcePosition();
    var padding = paddedCells;
    var firstBracket = source.IndexOf('[');
    for (var id = data.Contexts[tableId].FirstChild; id >= 0; id = data.Contexts[id].NextSibling) {
      var current = data.Contexts[id];
      if (current.Header) continue;
      var absoluteStart = checked(current.Source.Start + dataOffset);
      position.Advance(source, absoluteStart - offset);
      var rowStart = position.Chars;
      var physicalStart = LineStart(source, rowStart);
      var completeEnd = CompleteLineEnd(source, rowStart);
      if (completeEnd < 0 || (firstBracket >= 0 && firstBracket < completeEnd)) break;
      position.Advance(source, checked(current.Source.End + dataOffset - offset));
      while (blockIndex < blocks.Length && (blocks[blockIndex].Source.Start < absoluteStart
          || blocks[blockIndex].Kind == TranscriptMarkdownBlockKind.Value)) blockIndex++;
      if (blockIndex == blocks.Length) break;
      if (physicalStart > 0 && padding <= PaddingLimit && blockIndex > 0 && IsWholeFirstRow(blocks[blockIndex], current, absoluteStart)) {
        // Dependency blocks are published immediately before their host slice.
        var count = blockIndex;
        while (count > 0 && blocks[count - 1].Kind == TranscriptMarkdownBlockKind.Value) count--;
        if (count > 0 && blocks[count - 1].Source.Start < absoluteStart && blocks[count - 1].Source.End <= absoluteStart) {
          result = (count, physicalStart, new(start, quoteStarts, header, shadow, blank, columns, current.Position, padding));
        }
      }
      padding += MissingCells(source.AsSpan(rowStart, position.Chars - rowStart), columns);
    }
    return result;
  }

  bool IsWholeFirstRow(TranscriptMarkdownBlock block, MarkdownRenderContext row, int absoluteStart) {
    if (block.Source.Start != absoluteStart || block.Contexts.Count <= quoteStarts.Length + 1) return false;
    for (var index = 0; index < quoteStarts.Length; index++) {
      if (block.Contexts[index] is not { Kind: MarkdownElementKind.Quote } quote || quote.SourceStart != quoteStarts[index])
        return false;
    }
    return block.Contexts[quoteStarts.Length] is { Kind: MarkdownElementKind.Table } table && table.SourceStart == start
        && block.Contexts[quoteStarts.Length + 1] is { Kind: MarkdownElementKind.Row } first
        && first.SourceStart == absoluteStart && first.Position == row.Position
        && !first.Flags.HasFlag(TranscriptMarkdownContextState.ContinuesBefore);
  }

  int FindTable(MarkdownRenderData data, int offset) {
    var parent = 0;
    foreach (var quoteStart in quoteStarts) {
      parent = FindChild(data, parent, MarkdownElementKind.Quote, quoteStart - offset);
      if (parent < 0) return -1;
    }
    return FindChild(data, parent, MarkdownElementKind.Table, start - offset);
  }

  static int FindChild(MarkdownRenderData data, int parent, MarkdownElementKind kind, int start) {
    for (var id = data.Contexts[parent].FirstChild; id >= 0; id = data.Contexts[id].NextSibling)
      if (data.Contexts[id].Kind == kind && data.Contexts[id].Source.Start == start) return id;
    return -1;
  }

  static int OpenerTable(MarkdownRenderData data, int depth) {
    var id = data.Contexts[0].FirstChild;
    for (var index = 0; index < depth; index++) {
      if (id < 0 || data.Contexts[id].Kind != MarkdownElementKind.Quote) return -1;
      id = data.Contexts[id].FirstChild;
    }
    return id >= 0 && data.Contexts[id].Kind == MarkdownElementKind.Table ? id : -1;
  }

  static int LineStart(string source, int start) {
    while (start > 0 && source[start - 1] is not ('\r' or '\n')) start--;
    return start;
  }

  // Count padding only, not Markdown structure. Row boundaries, cell content,
  // and inline syntax are always determined by the actual GFM parser.
  static int MissingCells(ReadOnlySpan<char> line, int columns) {
    var index = 0;
    while (index < line.Length && line[index] is ' ' or '\t') index++;
    if (index < line.Length && line[index] == '|') {
      index++;
      while (index < line.Length && IsScannerSpace(line[index])) index++;
    }
    var start = index;
    var cells = 0;
    while (index < line.Length) {
      var value = line[index++];
      if (value == '\\' && index < line.Length && line[index] == '|') {
        index++;
      } else if (value == '|') {
        if (++cells >= columns) return 0;
        while (index < line.Length && IsScannerSpace(line[index])) index++;
        start = index;
      }
    }
    if (start < line.Length) cells++;
    return columns - cells;
  }

  static bool IsScannerSpace(char value) => value is ' ' or '\t' or '\v' or '\f';

  struct RowSourcePosition {
    internal int Chars { get; private set; }
    int bytes;

    internal void Advance(string source, int target) {
      while (bytes < target && Chars < source.Length) {
        var value = source[Chars++];
        if (char.IsHighSurrogate(value)) {
          Chars++;
          bytes += 4;
        } else {
          bytes += value switch { < '\x80' => 1, < '\x800' => 2, _ => 3 };
        }
      }
      if (bytes != target) throw new InvalidOperationException("A Markdown table row must align to a Unicode scalar.");
    }
  }
}
