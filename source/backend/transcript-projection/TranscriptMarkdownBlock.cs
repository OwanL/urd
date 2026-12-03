using System.Text.Json.Serialization;
using Urd.Core.MarkdownRendering;

namespace Urd.Core.TranscriptProjection;

internal readonly record struct TranscriptMarkdownIdentity(Guid EntryId, Guid MessageId, long EntryOrder);

internal enum TranscriptMarkdownBlockKind { Markdown = 0, Value = 1 }

[Flags]
internal enum TranscriptMarkdownContextState {
  None = 0, Ordered = 1, Loose = 2, Header = 4, ContinuesBefore = 8, ContinuesAfter = 16
}

internal readonly record struct TranscriptMarkdownGeometry(int TextUtf8Bytes, int LineBreaks);

// Array order supplies local context IDs, starting at one. Zero means no
// parent. SourceStart identifies the original construct across its slices.
// Detail is heading level, ordered-list start, table column count, or cell alignment.
// Tables use equal-width tracks keyed by the table origin and column count;
// a partial row places its cells on those same tracks by Position.
internal readonly record struct TranscriptMarkdownContext(
    MarkdownElementKind Kind, int SourceStart,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int Parent,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int TextStart,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int Position,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int Detail,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] TranscriptMarkdownContextState Flags);

internal readonly record struct TranscriptMarkdownText(
    int Context, MarkdownTextKind Kind, string Text, MarkdownSourceRange Source,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] MarkdownSourceMapping Mapping,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int Part,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Continued);

// Inline values are complete when Key is null. A non-null Key on a layout
// block refers to ordered Value-block fragments for this owner and kind.
internal readonly record struct TranscriptMarkdownValue(
    int Context, MarkdownValueKind Kind, string Text, MarkdownSourceRange Source,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Key = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int Part = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Continued = false);

internal sealed record TranscriptMarkdownBlock(
    string Id, int RepresentationVersion, TranscriptMarkdownIdentity Identity, int Order,
    TranscriptMarkdownBlockKind Kind, MarkdownSourceRange Source, string ContentStamp,
    TranscriptMarkdownGeometry Geometry, IReadOnlyList<TranscriptMarkdownContext> Contexts,
    IReadOnlyList<TranscriptMarkdownText> Text, IReadOnlyList<TranscriptMarkdownValue> Values) {
  // Formatter-local origin of a complete, independently packed reference root.
  internal int? ReferenceRoot { get; init; }
  internal IReadOnlyDictionary<TranscriptSupportKey, TranscriptMarkdownValue[]>? LocalSupport { get; init; }
  internal int RecordCount => Contexts.Count + Text.Count + Values.Count;
}
