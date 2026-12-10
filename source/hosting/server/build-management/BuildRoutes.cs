using System.Text.Json;

namespace Urd.Server;

internal static class BuildRoutes {
  internal static void MapBuildRoutes(this IEndpointRouteBuilder app, BuildManagement builds) {
    RouteGroupBuilder routes = app.MapGroup("/api/builds");
    routes.AddEndpointFilter<JsonRequestFilter>();
    routes.MapGet("", async () => Results.Ok(await builds.StatusAsync()));
    routes.MapPost("/build", (Delegate)((HttpContext http) => EmptyCommandAsync(http, () => Task.FromResult(builds.StartBuild()))));
    routes.MapPost("/switch", async (HttpContext http) => {
      try {
        JsonElement body = await http.Request.ReadFromJsonAsync<JsonElement>(http.RequestAborted);
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("buildId", out JsonElement id) ||
            id.ValueKind != JsonValueKind.String)
          return InvalidBody();
        return builds.Switch(id.GetString());
      } catch (JsonException) {
        return InvalidBody();
      } catch (BadHttpRequestException) {
        return InvalidBody();
      }
    });
    routes.MapPost("/confirm", (Delegate)((HttpContext http) => EmptyCommandAsync(http, builds.ConfirmAsync)));
    routes.MapPost("/rollback", (Delegate)((HttpContext http) => EmptyCommandAsync(http, () => Task.FromResult(builds.Rollback()))));
  }

  private static async Task<IResult> EmptyCommandAsync(HttpContext http, Func<Task<IResult>> command) {
    try {
      await HttpJson.RequireEmptyAsync(http.Request, http.RequestAborted);
    } catch (Exception failure) when (failure is JsonException or BadHttpRequestException or ArgumentException) {
      return InvalidBody();
    }
    return await command();
  }

  private static IResult InvalidBody() => Results.BadRequest(new { error = "Invalid request body." });
}
