using System.Text.Json;
using Urd.Core.Storage;

namespace Urd.Server;

internal static class WorkspaceTabRoutes {
  internal static void MapWorkspaceTabs(this IEndpointRouteBuilder app, UrdStore store, SessionEventHub events) {
    RouteGroupBuilder routes = app.MapGroup("/api/workspace/tabs");
    routes.AddEndpointFilter<JsonRequestFilter>();
    routes.AddRouteExceptionFilter(RouteExceptionPolicy.StorageAndShutdown);
    routes.MapGet("", () => Results.Ok(store.WorkspaceTabs.Read()));
    routes.MapPost("", async (HttpContext http) => {
      JsonElement request = await http.Request.ReadFromJsonAsync<JsonElement>(http.RequestAborted);
      if (!TryParse(request, out long revision, out Guid sessionId, out bool? pinned, out Guid? beforeId))
        return Results.BadRequest();
      WorkspaceTabResult result = store.WorkspaceTabs.Update(revision, sessionId, pinned, beforeId);
      if (result.Changed)
        events.WorkspaceTabsChanged();
      return result.Conflict ? Results.Conflict(result.Snapshot) : Results.Ok(result.Snapshot);
    });
  }

  private static bool TryParse(JsonElement request, out long revision, out Guid sessionId, out bool? pinned, out Guid? beforeId) {
    revision = 0;
    sessionId = Guid.Empty;
    pinned = null;
    beforeId = null;
    if (request.ValueKind != JsonValueKind.Object)
      return false;
    var fields = new HashSet<string>(StringComparer.Ordinal);
    foreach (JsonProperty property in request.EnumerateObject()) {
      if (!fields.Add(property.Name))
        return false;
      switch (property.Name) {
        case "revision":
          if (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetInt64(out revision) || revision < 0)
            return false;
          break;
        case "sessionId":
          if (property.Value.ValueKind != JsonValueKind.String || !property.Value.TryGetGuid(out sessionId))
            return false;
          break;
        case "pinned":
          if (property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return false;
          pinned = property.Value.GetBoolean();
          break;
        case "beforeId":
          if (property.Value.ValueKind == JsonValueKind.Null)
            break;
          if (property.Value.ValueKind != JsonValueKind.String || !property.Value.TryGetGuid(out Guid anchor))
            return false;
          beforeId = anchor;
          break;
        default:
          return false;
      }
    }
    return fields.Contains("revision") && fields.Contains("sessionId")
        && fields.Contains("pinned") != fields.Contains("beforeId");
  }
}
