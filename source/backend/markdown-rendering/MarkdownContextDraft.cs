namespace Urd.Core.MarkdownRendering;

// Extraction links each context in place; immutable render records are created once.
internal readonly record struct MarkdownContextDraft(
    MarkdownElementKind Kind, int Parent, MarkdownSourceRange Source, int FirstPiece, int FirstValue,
    int LastChild = -1, int FirstChild = -1, int NextSibling = -1, int ChildCount = 0,
    int PieceCount = 0, int ValueCount = 0, int Position = 0, int Level = 0,
    bool Ordered = false, bool Loose = false, bool Header = false,
    MarkdownTableAlignment Alignment = MarkdownTableAlignment.None, int HeaderCell = -1) {
  internal MarkdownRenderContext Freeze(int id, MarkdownSourceMap map) => new(id, Kind, Parent, FirstChild, NextSibling,
      ChildCount, map.Convert(Source), FirstPiece, PieceCount, FirstValue, ValueCount, Position,
      Level, Ordered, Loose, Header, Alignment, HeaderCell);
}
