using Urd.Core.Sessions;
using Urd.Core.ToolCallDisplay;

namespace Urd.Core.TranscriptProjection;

// A seek is independent of storage ranks and formatter-local IDs.
internal sealed record TranscriptSourceAnchor(TranscriptEntryRef Entry, int Utf8Offset, bool Before = false);

internal sealed record TranscriptWindowNeighbor(TranscriptSourceAnchor Source, bool AdjacentEntry = false);

// Render rows and their separately resolved, mutable facts form one flat window.
internal sealed record TranscriptBlockWindow(TranscriptPositionState State, int FormatterVersion,
    IReadOnlyList<TranscriptBlock> Blocks, IReadOnlyList<TranscriptRowFacts> Rows,
    bool HasBefore, bool HasAfter, TranscriptFoldProjection Projection, bool ProjectionPending = false,
    TranscriptSourceAnchor? Anchor = null, TranscriptWindowNeighbor? Before = null, TranscriptWindowNeighbor? After = null);

internal enum TranscriptBlockKind { Markdown, User, Text, Tool, ToolCompletion, Compaction, WorkedFor }

internal sealed record TranscriptBlock(string Id, long EntryOrder, TranscriptBlockKind Kind,
    TranscriptMarkdownBlock? Markdown = null);

internal sealed record TranscriptRowFacts(long EntryOrder, TranscriptEntryDescriptor Entry,
    ToolCallLabel? ToolLabel, TranscriptChildFacts? Child, TranscriptFoldFacts? Fold,
    IReadOnlyList<TranscriptManagedImage> ManagedImages, long PrefixWeight, long Weight,
    IReadOnlyList<string>? PreparationInWork = null);

internal sealed record TranscriptChildFacts(Guid SessionId, string? Title, string? ModelId,
    decimal? CostUsd, bool CostPartial);

internal sealed record TranscriptFoldFacts(long FirstOrder, long AnswerOrder, long? WorkingMs,
    IReadOnlyList<PrepassSummary>? Preparation = null);

internal sealed record TranscriptManagedImage(string Key, int ByteLength, int? Width, int? Height);

internal readonly record struct TranscriptImageKey(long EntryOrder, string Key);
