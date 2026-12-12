using Urd.Core.Sessions;
using static Urd.Server.HttpRouteHelpers;

namespace Urd.Server;

// Live execution-tree reads and call-scoped cancellation; Core owns identity and cancellation.
internal static class SessionActivityRoutes {
  internal static void MapSessionActivityRoutes(this RouteGroupBuilder routes, SessionManager sessions) {
    routes.MapGetWithQuery("/{sessionId}/activity", (HttpContext http, Guid sessionId, Guid executionId) =>
        ReadAsync(http, sessions, sessionId, executionId));
    routes.MapPost("/{sessionId}/activity/cancel", (HttpContext http, Guid sessionId) =>
        CancelAsync(http, sessions, sessionId));
  }

  private static async Task<IResult> ReadAsync(HttpContext http, SessionManager sessions, Guid sessionId, Guid executionId) {
    if (sessionId == Guid.Empty || executionId == Guid.Empty)
      return Results.BadRequest();
    return JsonNullOrOk(await sessions.ReadActivityAsync(sessionId, executionId, http.RequestAborted));
  }

  private static async Task<IResult> CancelAsync(HttpContext http, SessionManager sessions, Guid rootId) {
    CancelActivityRequest? request = await http.Request.ReadFromJsonAsync<CancelActivityRequest>(http.RequestAborted);
    if (rootId == Guid.Empty || request is null || request.RootExecutionId == Guid.Empty || request.SessionId == Guid.Empty
        || request.ExecutionId == Guid.Empty || request.RequestId == Guid.Empty || string.IsNullOrWhiteSpace(request.CallId))
      return Results.BadRequest();

    // The request token can abandon admission, not the cancellation or its cleanup once accepted.
    bool requested = await sessions.RequestCancelActivityCallAsync(rootId, request.RootExecutionId, request.SessionId,
        request.ExecutionId, request.RequestId, request.CallId, http.RequestAborted);
    return requested ? Results.Ok(new { requested }) : Results.Conflict();
  }

  private sealed record CancelActivityRequest(Guid RootExecutionId, Guid SessionId, Guid ExecutionId,
      Guid RequestId, string? CallId);
}
