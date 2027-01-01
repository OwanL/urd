using Urd.Core.Compaction;
using Urd.Core.Sessions;

namespace Urd.Server;

// Binds transcript reads to the session route group.
internal static class SessionTranscriptRoutes {
  private const int MaxToolCallTranscriptCharacters = 65_536;

  internal static void MapSessionTranscriptRoutes(this RouteGroupBuilder routes, SessionManager sessions) {
    routes.MapGetWithQuery("/{sessionId}/tool-calls/{requestId}/{callId}", (HttpContext http, Guid sessionId,
        Guid requestId, string callId, [AsParameters] ToolCallTranscriptQuery query) =>
        ReadToolCallTranscriptAsync(http, sessions, sessionId, requestId, callId, query));
    routes.MapGetWithQuery("/{sessionId:guid}/markdown-images/{executionId:guid}/{messageId:guid}/{key}",
        (HttpContext http, Guid sessionId, Guid executionId, Guid messageId, string key, long historyRevision) =>
            ReadMarkdownImageAsync(http, sessions, sessionId, executionId, messageId, key, historyRevision));
    routes.MapGetWithQuery("/{sessionId}/content", (HttpContext http, Guid sessionId, [AsParameters] ContentQuery query) =>
        ReadContentAsync(http, sessions, sessionId, query));
    routes.MapGetWithQuery("/{sessionId}/compactions/{compactionId}", (HttpContext http, Guid sessionId,
        Guid compactionId, long expectedHistoryRevision) =>
        WithTranscriptAsync(http, sessions, sessionId, async transcript => {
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
      Func<SessionTranscript, Task<IResult>> read) {
    if (sessionId == Guid.Empty)
      return Results.BadRequest();

    SessionTranscript transcript = (await sessions.GetTranscriptAsync(sessionId, http.RequestAborted)).Transcript;
    return await read(transcript);
  }

  private static Task<IResult> ReadToolCallTranscriptAsync(HttpContext http, SessionManager sessions,
      Guid sessionId, Guid requestId, string callId, ToolCallTranscriptQuery query) {
    callId = SubagentRoutes.DecodeCallId(http, callId);
    if (requestId == Guid.Empty || string.IsNullOrWhiteSpace(callId)
        || query.ExpectedHistoryRevision < 0 || query.Returned is null || query.Full is null)
      return Task.FromResult<IResult>(Results.BadRequest());

    return WithTranscriptAsync(http, sessions, sessionId, async reader => {
      ToolCallTranscript? transcript = await reader.ReadToolCallTranscriptAsync(
          query.ExpectedHistoryRevision, requestId, callId, query.Returned.Value,
          query.Full.Value ? null : MaxToolCallTranscriptCharacters, http.RequestAborted);
      return transcript is null ? Results.NotFound() : Results.Ok(transcript);
    });
  }

  private static Task<IResult> ReadMarkdownImageAsync(HttpContext http, SessionManager sessions, Guid sessionId,
      Guid executionId, Guid messageId, string key, long historyRevision) {
    if (executionId == Guid.Empty || messageId == Guid.Empty || historyRevision < 0)
      return Task.FromResult<IResult>(Results.BadRequest());
    var message = new MessageRef(executionId, messageId, MessageRole.Assistant, historyRevision);
    return WithTranscriptAsync(http, sessions, sessionId, async transcript => {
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
    return WithTranscriptAsync(http, sessions, sessionId, async transcript =>
        Results.Ok(await transcript.ReadContentAsync(cursor, query.ForEdit, http.RequestAborted)));
  }

  private sealed record ToolCallTranscriptQuery(long ExpectedHistoryRevision, bool? Returned, bool? Full);

  // Flat, required query members construct Core's segment-local content cursor.
  private sealed record ContentQuery(
      Guid ExecutionId, Guid MessageId, string Role, long HistoryRevision, long SegmentIndex, int Utf8Offset,
      bool ForEdit = false);
}
