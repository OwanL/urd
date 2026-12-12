using Microsoft.Data.Sqlite;

namespace Urd.Server;

// Shares shutdown, storage-failure and nullable JSON response rules across routes.
internal static class HttpRouteHelpers {
  // The .NET 10 generated binder can treat empty query values as zero or null. Keep runtime
  // binding for typed query parameters so malformed requests still return 400.
#pragma warning disable RDG002
  internal static RouteHandlerBuilder MapGetWithQuery(this IEndpointRouteBuilder routes, string pattern, Delegate handler) =>
      routes.MapGet(pattern, handler);

  internal static RouteHandlerBuilder MapPostWithQuery(this IEndpointRouteBuilder routes, string pattern, Delegate handler) =>
      routes.MapPost(pattern, handler);
#pragma warning restore RDG002

  internal static bool IsApplicationStopping(HttpContext http) =>
      http.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested;

  internal static bool IsStorageFailure(Exception failure) => failure is SqliteException or InvalidDataException;

  // Absence is not a refusal decision, and must be JSON null rather than an empty response.
  internal static IResult JsonNullOrOk(object? value) =>
      value is null ? Results.Content("null", "application/json") : Results.Ok(value);
}
