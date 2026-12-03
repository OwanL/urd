using Urd.Core.Compaction;
using Urd.Core.Execution;
using Urd.Core.Sessions;
using Urd.Core.ToolCallDisplay;

namespace Urd.Server;

// Binds transcript reads to the session route group.
internal static class SessionTranscriptRoutes {
  private const int MaxToolCallTranscriptCharacters = 65_536;

  internal static void MapSessionTranscriptRoutes(this RouteGroupBuilder routes, SessionManager sessions) {
    routes.MapGet("/{sessionId}/history", (HttpContext http, Guid sessionId, [AsParameters] HistoryQuery query) =>
        ReadHistoryAsync(http, sessions, sessionId, query));
    routes.MapGet("/{sessionId}/tool-calls/{requestId}/{callId}", (HttpContext http, Guid sessionId,
        Guid requestId, string callId, [AsParameters] ToolCallTranscriptQuery query) =>
        ReadToolCallTranscriptAsync(http, sessions, sessionId, requestId, callId, query));
    routes.MapGet("/{sessionId}/positions", (HttpContext http, Guid sessionId,
        [AsParameters] PositionSummaryQuery query) => ReadPositionSummaryAsync(http, sessions, sessionId, query));
    routes.MapGet("/{sessionId:guid}/markdown-images/{executionId:guid}/{messageId:guid}/{key}",
        (HttpContext http, Guid sessionId, Guid executionId, Guid messageId, string key, long historyRevision) =>
            ReadMarkdownImageAsync(http, sessions, sessionId, executionId, messageId, key, historyRevision));
    routes.MapGet("/{sessionId}/content", (HttpContext http, Guid sessionId, [AsParameters] ContentQuery query) =>
        ReadContentAsync(http, sessions, sessionId, query));
    routes.MapGet("/{sessionId}/compactions/{compactionId}", (HttpContext http, Guid sessionId,
        Guid compactionId, long expectedHistoryRevision) =>
        WithTranscriptAsync(http, sessions, sessionId, async (transcript, _) => {
          CompactionSummary? summary = await transcript.ReadCompactionAsync(compactionId,
              expectedHistoryRevision, http.RequestAborted);
          return summary is null ? Results.NotFound() : Results.Ok(summary);
        }));
    routes.MapGet("/{sessionId}/subagent-view", (HttpContext http, Guid sessionId) =>
        ReadSubagentViewAsync(http, sessions, sessionId));
  }

  private static async Task<IResult> ReadSubagentViewAsync(HttpContext http, SessionManager sessions, Guid sessionId) {
    if (sessionId == Guid.Empty)
      return Results.BadRequest();

    SubagentView? view = await sessions.ReadSubagentViewAsync(sessionId, http.RequestAborted);
    return view is null ? Results.NotFound() : Results.Ok(view);
  }

  internal static async Task<IResult> WithTranscriptAsync(HttpContext http, SessionManager sessions, Guid sessionId,
      Func<SessionTranscript, string?, Task<IResult>> read) {
    if (sessionId == Guid.Empty)
      return Results.BadRequest();

    var (transcript, workingDirectory) = await sessions.GetTranscriptAsync(sessionId, http.RequestAborted);
    return await read(transcript, workingDirectory);
  }

  private static Task<IResult> ReadHistoryAsync(
      HttpContext http, SessionManager sessions, Guid sessionId, HistoryQuery query) {
    TranscriptHistoryMode? mode = query.Mode switch {
      "latest" => TranscriptHistoryMode.Latest,
      "before" => TranscriptHistoryMode.Before,
      "after" => TranscriptHistoryMode.After,
      "around" => TranscriptHistoryMode.Around,
      _ => null
    };
    TranscriptEntryKind? kind = query.Kind switch {
      "user" => TranscriptEntryKind.User,
      "text" => TranscriptEntryKind.Text,
      "tool" => TranscriptEntryKind.Tool,
      "toolCompletion" => TranscriptEntryKind.ToolCompletion,
      "compaction" => TranscriptEntryKind.Compaction,
      _ => null
    };
    if (mode is null || query.ExpectedHistoryRevision < 0)
      return Task.FromResult<IResult>(Results.BadRequest());
    bool hasAnyAnchor = query.ExecutionId is not null || query.EntryId is not null || query.Kind is not null;
    bool hasCompleteAnchor = query.ExecutionId is not null && query.EntryId is not null && kind is not null;
    bool isLatest = mode == TranscriptHistoryMode.Latest;
    if ((isLatest && hasAnyAnchor) || (!isLatest && !hasCompleteAnchor))
      return Task.FromResult<IResult>(Results.BadRequest());
    TranscriptEntryRef? anchor = hasAnyAnchor
        ? new(query.ExecutionId!.Value, query.EntryId!.Value, kind!.Value, query.ExpectedHistoryRevision) : null;
    var history = new TranscriptHistoryQuery(mode.Value, query.ExpectedHistoryRevision, anchor);
    return WithTranscriptAsync(http, sessions, sessionId, async (transcript, workingDirectory) => {
      TranscriptHistoryPage page = await transcript.ReadHistoryAsync(history, http.RequestAborted);
      return Results.Ok(ToHistoryPage(workingDirectory, page));
    });
  }

  private static Task<IResult> ReadToolCallTranscriptAsync(HttpContext http, SessionManager sessions,
      Guid sessionId, Guid requestId, string callId, ToolCallTranscriptQuery query) {
    if (requestId == Guid.Empty || string.IsNullOrWhiteSpace(callId)
        || query.ExpectedHistoryRevision < 0 || query.Returned is null || query.Full is null)
      return Task.FromResult<IResult>(Results.BadRequest());

    return WithTranscriptAsync(http, sessions, sessionId, async (reader, _) => {
      ToolCallTranscript? transcript = await reader.ReadToolCallTranscriptAsync(
          query.ExpectedHistoryRevision, requestId, callId, query.Returned.Value,
          query.Full.Value ? null : MaxToolCallTranscriptCharacters, http.RequestAborted);
      return transcript is null ? Results.NotFound() : Results.Ok(transcript);
    });
  }

  private static Task<IResult> ReadPositionSummaryAsync(
      HttpContext http, SessionManager sessions, Guid sessionId, PositionSummaryQuery query) {
    if (query.ExpectedHistoryRevision < 0)
      return Task.FromResult<IResult>(Results.BadRequest());

    return WithTranscriptAsync(http, sessions, sessionId, async (transcript, _) => {
      TranscriptPositionState state = await transcript.ReadPositionSummaryAsync(
          query.ExpectedHistoryRevision, http.RequestAborted);
      return Results.Ok(ToPositionSummary(state));
    });
  }

  private static PositionSummaryDto ToPositionSummary(TranscriptPositionState state) => new(
      state.SessionId, state.HistoryRevision, state.PositionVersion, state.EntryCount, state.TotalWeight);

  private static HistoryPageDto ToHistoryPage(string? workingDirectory, TranscriptHistoryPage page) => new(
      page.SessionId, page.HistoryRevision, page.Entries, ToolCallLabelSet.CreateLookup(page.Entries, workingDirectory),
      page.HasBefore, page.HasAfter, page.Settlements);

  private static Task<IResult> ReadMarkdownImageAsync(HttpContext http, SessionManager sessions, Guid sessionId,
      Guid executionId, Guid messageId, string key, long historyRevision) {
    if (executionId == Guid.Empty || messageId == Guid.Empty || historyRevision < 0)
      return Task.FromResult<IResult>(Results.BadRequest());
    var message = new MessageRef(executionId, messageId, MessageRole.Assistant, historyRevision);
    return WithTranscriptAsync(http, sessions, sessionId, async (transcript, _) => {
      var image = await transcript.ReadMarkdownImageAsync(message, key, http.RequestAborted);
      return image is null ? Results.NotFound() : Results.Bytes(image.Data, image.MediaType);
    });
  }

  private static Task<IResult> ReadContentAsync(
      HttpContext http, SessionManager sessions, Guid sessionId, ContentQuery query) {
    MessageRole? role = query.Role switch {
      "user" => MessageRole.User,
      "assistant" => MessageRole.Assistant,
      _ => null
    };
    if (query.ExecutionId == Guid.Empty || query.MessageId == Guid.Empty || role is null
        || query.HistoryRevision < 0 || query.SegmentIndex < 0 || query.Utf8Offset < 0)
      return Task.FromResult<IResult>(Results.BadRequest());

    var message = new MessageRef(query.ExecutionId, query.MessageId, role.Value, query.HistoryRevision);
    var cursor = new MessageContentCursor(message, query.SegmentIndex, query.Utf8Offset);
    return WithTranscriptAsync(http, sessions, sessionId, async (transcript, _) =>
        Results.Ok(await transcript.ReadContentAsync(cursor, http.RequestAborted)));
  }

  private sealed record HistoryQuery(
      string Mode, long ExpectedHistoryRevision, Guid? ExecutionId, Guid? EntryId, string? Kind);
  private sealed record ToolCallTranscriptQuery(long ExpectedHistoryRevision, bool? Returned, bool? Full);

  private sealed record PositionSummaryQuery(long ExpectedHistoryRevision);
  private sealed record PositionSummaryDto(
      Guid SessionId, long HistoryRevision, long PositionVersion, long EntryCount, long TotalWeight);

  private sealed record HistoryPageDto(
      Guid SessionId, long HistoryRevision, IReadOnlyList<TranscriptEntryDescriptor> Entries,
      IReadOnlyDictionary<string, ToolCallLabel> ToolLabels, bool HasBefore, bool HasAfter,
      IReadOnlyList<SessionExecutionResult> Settlements);

  // Flat, required query members construct Core's segment-local content cursor.
  private sealed record ContentQuery(
      Guid ExecutionId, Guid MessageId, string Role, long HistoryRevision, long SegmentIndex, int Utf8Offset);
}
