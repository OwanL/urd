using Urd.Core.Sessions;
using static Urd.Server.SessionRoutes;

namespace Urd.Server;

internal static class SessionUserQuestionRoutes {
  internal static void MapSessionUserQuestionRoutes(this RouteGroupBuilder routes, SessionManager sessions) {
    routes.MapGet("/{sessionId}/user-questions", (HttpContext http, Guid sessionId) =>
        WithSessionAsync(http, sessions, sessionId, async session =>
            Results.Ok(await session.ReadUserQuestionsAsync(http.RequestAborted))));
    routes.MapGet("/{sessionId}/user-questions/{questionId}/markdown-images/{key}",
        (HttpContext http, Guid sessionId, Guid questionId, string key) => {
          if (questionId == Guid.Empty)
            return Task.FromResult<IResult>(Results.BadRequest());
          http.Response.Headers.CacheControl = "no-store";
          return WithSessionAsync(http, sessions, sessionId, async session => {
            var image = await session.ReadUserQuestionImageAsync(questionId, key, http.RequestAborted);
            return image is null ? Results.NotFound() : Results.Bytes(image.Data, image.MediaType);
          });
        });
    routes.MapPost("/{sessionId}/user-questions/{questionId}/answer", (HttpContext http, Guid sessionId, Guid questionId) =>
        WithSessionAsync(http, sessions, sessionId, async session => {
          UserAnswerRequest? request = await http.Request.ReadFromJsonAsync<UserAnswerRequest>(http.RequestAborted);
          if (request?.Answer is not { } answer || questionId == Guid.Empty)
            return Results.BadRequest();

          // Once accepted, delivering the answer does not depend on the browser's connection.
          return await session.AnswerUserQuestionAsync(questionId, answer, http.RequestAborted)
              ? Results.Ok(new { answer }) : Results.Conflict();
        }));
  }

  private sealed record UserAnswerRequest(string? Answer);
}
