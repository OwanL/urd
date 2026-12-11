namespace Urd.Server;

internal static class ProfileSecretsRoutes {
  internal static void MapProfileSecrets(this IEndpointRouteBuilder app, ProfileSecrets secrets) {
    RouteGroupBuilder routes = app.MapGroup("/api/profile-secrets");
    routes.AddEndpointFilter<JsonRequestFilter>();
    routes.AddRouteExceptionFilter();
    routes.MapGet("", () => Results.Ok(secrets.Status));
    routes.MapPost("/retry", async (HttpContext http) => {
      await HttpJson.RequireEmptyAsync(http.Request, http.RequestAborted);
      return Results.Ok(secrets.Retry());
    });
  }
}
