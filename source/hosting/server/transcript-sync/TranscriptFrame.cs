using System.Text.Json;
using System.Text.Json.Serialization;
using Urd.Core.Sessions;
using Urd.Core.TranscriptProjection;

namespace Urd.Server;

// The body is shared by pages; the stream adds its own requestId without re-encoding it.
internal sealed record TranscriptFrame(string Name, byte[] Body) {
  internal const int MaxBytes = 48 * 1024;
  internal const int MaxParts = 16;
  // Covers the event line, data prefix, per-page request ID and terminating newlines.
  internal const int RequestEnvelopeBytes = 96;
  internal int Bytes => Body.Length + RequestEnvelopeBytes;

  internal static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web) {
    Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
  };

  internal static TranscriptFrame Reset(TranscriptFrameCursor cursor, string reason, int formatter) =>
      Encode("transcriptReset", new(cursor.Session, cursor.Epoch, cursor.HistoryRevision,
          formatter, cursor.Sequence, Reason: reason));

  internal static TranscriptFrame Invalidate(TranscriptFrameCursor cursor, Guid[] sessions, int formatter) =>
      Encode("transcriptInvalidate", new(cursor.Session, cursor.Epoch, cursor.HistoryRevision,
          formatter, cursor.Sequence, InvalidatedSessions: sessions));

  internal static TranscriptFrame Projection(TranscriptFrameCursor cursor, TranscriptProjectionError? error, int formatter) =>
      Encode("transcriptProjection", new(cursor.Session, cursor.Epoch, cursor.HistoryRevision,
          formatter, cursor.Sequence, Projection: new(error?.Reason, error?.Retryable ?? false)));

  internal static TranscriptFrameData BatchData(TranscriptFrameCursor cursor, int formatterVersion,
      TranscriptViewportUpdate? update, TranscriptControlFrame control, bool includeSnapshot) {
    var viewport = update?.Viewport;
    return new(cursor.Session, cursor.Epoch, cursor.HistoryRevision,
        formatterVersion, cursor.Sequence, viewport?.Target,
        viewport?.Anchor, viewport?.BeforeCursor, viewport?.AfterCursor, 0, 1, update?.Window,
        includeSnapshot ? control.Snapshot : null, control.SnapshotVersion, control.QuestionsVersion,
        control.Status, control.Drafts, control.Metrics, control.PlacedInputIds, ReplaceRange: update?.ReplaceRange);
  }

  internal static TranscriptFrame Encode(string name, TranscriptFrameData data) =>
      new(name, JsonSerializer.SerializeToUtf8Bytes(data, Json));

  internal static TranscriptViewportPart? WithoutRecords(TranscriptViewportPart? window) =>
      window is null ? null : window with { Blocks = [], Rows = [] };
}

internal readonly record struct TranscriptFrameCursor(Guid Session, Guid Epoch, long HistoryRevision, long Sequence);

internal sealed record TranscriptFrameData(Guid Session, Guid Epoch, long HistoryRevision, int FormatterVersion, long Sequence,
    TranscriptWatchTarget? Target = null, TranscriptWatchTarget? Anchor = null,
    string? BeforeCursor = null, string? AfterCursor = null, int? PartIndex = null, int? PartCount = null,
    TranscriptViewportPart? Window = null, SessionSnapshot? Snapshot = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? SnapshotVersion = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? QuestionsVersion = null,
    TranscriptStatusFrame? Status = null, IReadOnlyList<TranscriptDraftFrame>? Drafts = null, SessionMetricsUpdate? Metrics = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<Guid>? PlacedInputIds = null,
    string? Reason = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TranscriptReplaceRange? ReplaceRange = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TranscriptProjectionFrame? Projection = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid[]? InvalidatedSessions = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? BaseSequence = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Watermark = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RowStamp = null);

internal sealed record TranscriptControlFrame(SessionSnapshot Snapshot, long SnapshotVersion, long QuestionsVersion,
    TranscriptStatusFrame Status, TranscriptDraftFrame[] Drafts, SessionMetricsUpdate Metrics,
    IReadOnlyList<Guid> PlacedInputIds, string SnapshotStamp);

internal sealed record TranscriptStatusFrame(Guid Session, Guid Boot, long Version, string Status, string? Title,
    bool HasPendingUserQuestion, IReadOnlyList<SessionPause>? Pauses);

internal sealed record TranscriptDraftFrame(Guid Session, Guid Boot, long Version, Guid ExecutionId, Guid RequestId,
    Guid EntryId, string CallId, string Name, int Order, string State, long ArgumentBytes, string Head, string Tail, string? Field);

internal sealed record TranscriptViewport(TranscriptWatchTarget Target, TranscriptWatchTarget? Anchor,
    TranscriptBlockWindow Window, string? BeforeCursor, string? AfterCursor);

internal sealed record TranscriptPageFrame(Guid RequestId, TranscriptFrame Frame);

// A formatting job's state is not a board or a reconciled sequence.
internal sealed record TranscriptProjectionFrame(TranscriptProjectionErrorReason? Error, bool Retryable);
