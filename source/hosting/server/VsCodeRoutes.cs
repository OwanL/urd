namespace Urd.Server;

internal static class VsCodeRoutes {
  internal static void MapVsCode(this IEndpointRouteBuilder app, VsCodeSidebar? sidebar, Func<Uri?> origin) {
    var routes = app.MapGroup("/api/hosting/vscode");
    routes.AddEndpointFilter<JsonRequestFilter>();
    routes.AddRouteExceptionFilter(RouteExceptionPolicy.ArgumentErrorBody | RouteExceptionPolicy.CancellationStatus);
    routes.MapGet("", (HttpContext http) => {
      if (!LanHostingRoutes.IsLocal(http, origin()))
        return Results.StatusCode(StatusCodes.Status403Forbidden);
      return Results.Ok(new { available = sidebar is not null });
    });
    routes.MapPost("", async (HttpContext http) => {
      Uri? local = origin();
      if (!LanHostingRoutes.IsLocal(http, local))
        return Results.StatusCode(StatusCodes.Status403Forbidden);
      await HttpJson.RequireEmptyAsync(http.Request, http.RequestAborted);
      if (sidebar is null)
        return Results.NotFound(new { error = "Open Urd on the local desktop with its default profile." });
      try {
        await sidebar.OpenAsync(http.RequestAborted, local);
        return Results.NoContent();
      } catch (Exception failure) when (failure is InvalidOperationException or TimeoutException) {
        return Results.Conflict(new { error = failure.Message });
      } catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) {
        return Results.Json(new { error = "Could not open VS Code. Check the installation and file permissions." },
            statusCode: StatusCodes.Status500InternalServerError);
      }
    });
  }
}
