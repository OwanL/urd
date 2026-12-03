namespace Urd.Core.MarkdownRendering;

// These numbers are deliberate wire identifiers and must remain stable.
public enum MarkdownElementKind {
  Document = 0, Paragraph = 1, Heading = 2, Quote = 3, List = 4, Item = 5, Code = 6, CodeLine = 7,
  Table = 8, Row = 9, Cell = 10, Emphasis = 11, Strong = 12, InlineCode = 13, Link = 14, ThematicBreak = 15, Image = 16,
  Html = 17
}

public enum MarkdownTextKind { Text = 0, Literal = 1, Code = 2, SoftBreak = 3, HardBreak = 4, ThematicBreak = 5 }
public enum MarkdownSourceMapping { Exact = 0, Containing = 1, Container = 2 }
public enum MarkdownValueKind { Destination = 0, Title = 1, Language = 2, FenceInfo = 3, OrderedStart = 4, ImageKey = 5 }
internal enum MarkdownTableAlignment { None = 0, Left = 1, Center = 2, Right = 3 }

public readonly record struct MarkdownSourceRange(int Start, int End);

// Context source is a structural containing range, never a character mapping.
internal sealed record MarkdownRenderContext(
    int Id, MarkdownElementKind Kind, int Parent, int FirstChild, int NextSibling, int ChildCount,
    MarkdownSourceRange Source, int FirstPiece, int PieceCount,
    int FirstValue, int ValueCount, int Position = 0, int Level = 0,
    bool Ordered = false, bool Loose = false, bool Header = false,
    MarkdownTableAlignment Alignment = MarkdownTableAlignment.None);

internal sealed record MarkdownTextPiece(
    int Id, int Context, MarkdownTextKind Kind, string Text,
    MarkdownSourceRange Source, MarkdownSourceMapping Mapping,
    int Part, bool Continued);

internal readonly record struct MarkdownValue(MarkdownValueKind Kind, string Text);

internal sealed record MarkdownRenderData(
    int SourceUtf8Bytes, MarkdownTextPiece[] Pieces, MarkdownRenderContext[] Contexts, MarkdownValue[] Values) {
  internal IReadOnlySet<int>? ReferencePackingRoots { get; init; }
}
