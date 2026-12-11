using Urd.Core.Sessions;
using static Urd.Server.HttpRouteHelpers;

namespace Urd.Server;

// Addresses work by the identity the initiating client has before its execution is visible.
internal static class SessionOperationRoutes {
  internal static void MapSessionOperationRoutes(this RouteGroupBuilder routes, SessionManager sessions) {
    MapInterrupt(routes, sessions, "/{sessionId}/message-submissions/{operationId}/interrupt", SessionOperationKind.Message);
    MapInterrupt(routes, sessions, "/{sessionId}/continuations/{operationId}/interrupt", SessionOperationKind.Continuation);
    MapInterrupt(routes, sessions, "/{sessionId}/prompt-queue/{operationId}/interrupt", SessionOperationKind.Prompt);
    MapInterrupt(routes, sessions, "/{sessionId}/prompt-queue/resumptions/{operationId}/interrupt", SessionOperationKind.QueueResume);
    routes.MapGet("/{sessionId}/prompt-queue/resumptions/{operationId}", (HttpContext http, Guid sessionId, Guid operationId) =>
        ReadQueueResumeAsync(http, sessions, sessionId, operationId));
    routes.MapPost("/{sessionId}/prompt-queue/interrupts/{interruptId}/resume/{operationId}",
        (HttpContext http, Guid sessionId, Guid interruptId, Guid operationId) =>
            ResumeQueueAsync(http, sessions, sessionId, interruptId, operationId));
  }

  private static void MapInterrupt(RouteGroupBuilder routes, SessionManager sessions, string path, SessionOperationKind kind) =>
      routes.MapPost(path, (HttpContext http, Guid sessionId, Guid operationId) =>
          InterruptAsync(http, sessions, sessionId, new(kind, operationId)));

  private static async Task<IResult> InterruptAsync(HttpContext http, SessionManager sessions, Guid sessionId,
      SessionOperation operation) {
    if (operation.Id == Guid.Empty)
      return Results.BadRequest();
    await HttpJson.RequireEmptyAsync(http.Request, http.RequestAborted);
    return await ApplyAsync(http, sessions, sessionId, session => session.InterruptOperationAsync(operation));
  }

  private static async Task<IResult> ResumeQueueAsync(HttpContext http, SessionManager sessions, Guid sessionId,
      Guid interruptId, Guid operationId) {
    if (interruptId == Guid.Empty || operationId == Guid.Empty)
      return Results.BadRequest();
    await HttpJson.RequireEmptyAsync(http.Request, http.RequestAborted);
    return await ApplyAsync(http, sessions, sessionId, session => session.ResumePromptQueueAsync(interruptId, operationId));
  }

  private static Task<IResult> ReadQueueResumeAsync(HttpContext http, SessionManager sessions, Guid sessionId, Guid operationId) {
    if (operationId == Guid.Empty)
      return Task.FromResult<IResult>(Results.BadRequest());
    return SessionRoutes.WithSessionAsync(http, sessions, sessionId, async session =>
        JsonNullOrOk(await session.ReadPromptQueueResumeAsync(operationId, http.RequestAborted)));
  }

  private static async Task<IResult> ApplyAsync<T>(HttpContext http, SessionManager sessions, Guid sessionId,
      Func<PrimarySession, Task<T>> apply) {
    try {
      // Browser disconnect cannot undo the committed interrupt or release.
      return await SessionRoutes.WithSessionAsync(http, sessions, sessionId, async session => Results.Ok(await apply(session)));
    } catch (OperationInterruptUnavailableException) {
      return Results.Conflict();
    }
  }
}
