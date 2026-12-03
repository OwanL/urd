using Urd.Core.Sessions;
using Urd.Core.ToolCallDisplay;

namespace Urd.Core.TranscriptProjection;

// A seek is independent of storage ranks and formatter-local IDs.
internal sealed record TranscriptSourceAnchor(TranscriptEntryRef Entry, int Utf8Offset, bool Before = false);

// Render rows and their separately resolved, mutable facts form one flat window.
internal sealed record TranscriptBlockWindow(TranscriptPositionState State, int FormatterVersion,
    IReadOnlyList<TranscriptProjectedBlock> Blocks, IReadOnlyList<TranscriptRowFacts> Rows,
    bool HasBefore, bool HasAfter, TranscriptFoldProjection? Projection = null,
    IReadOnlyDictionary<string, byte[]>? Support = null, bool ProjectionPending = false);

internal enum TranscriptProjectedKind { Markdown, User, Text, Tool, ToolCompletion, Compaction, WorkedFor }

internal sealed record TranscriptProjectedBlock(string Id, long EntryOrder, TranscriptProjectedKind Kind,
    TranscriptMarkdownBlock? Markdown = null);

internal sealed record TranscriptRowFacts(long EntryOrder, TranscriptEntryDescriptor Entry,
    ToolCallLabel? ToolLabel, TranscriptChildFacts? Child, TranscriptFoldFacts? Fold,
    IReadOnlyList<TranscriptManagedImage> ManagedImages);

internal sealed record TranscriptChildFacts(Guid SessionId, string? Title, string? ModelId,
    decimal? CostUsd, bool CostPartial);

internal sealed record TranscriptFoldFacts(long FirstOrder, long AnswerOrder, long? WorkingMs);

internal sealed record TranscriptManagedImage(string Key, int ByteLength, int? Width, int? Height);

internal readonly record struct TranscriptImageKey(long EntryOrder, string Key);
