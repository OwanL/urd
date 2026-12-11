using System.Net;

namespace Urd.Server;

internal static class ProfileSecretsRoutes {
  internal static void MapProfileSecrets(this IEndpointRouteBuilder app, ProfileSecrets secrets, bool readOnly = false) {
    RouteGroupBuilder routes = app.MapGroup("/api/profile-secrets");
    routes.AddEndpointFilter<JsonRequestFilter>();
    routes.AddRouteExceptionFilter();
    if (readOnly) {
      // LAN clients need readiness to add providers, but can't trigger an unlock or get a root command.
      routes.MapGet("", () => ReadRemoteStatus(secrets.Status));
      return;
    }
    routes.MapGet("", (HttpContext http) => Results.Ok(ForBrowser(http, secrets.Status)));
    routes.MapPost("/retry", async (HttpContext http) => {
      await HttpJson.RequireEmptyAsync(http.Request, http.RequestAborted);
      return Results.Ok(ForBrowser(http, secrets.Retry()));
    });
  }

  private static IResult ReadRemoteStatus(ProfileSecretsStatus status) =>
      status.State is ProfileSecretsState.Initializing or ProfileSecretsState.Available
          ? Results.Ok(new ProfileSecretsStatus(status.State)) : Results.StatusCode(StatusCodes.Status403Forbidden);

  private static ProfileSecretsStatus ForBrowser(HttpContext http, ProfileSecretsStatus status) {
    if (status.SetupCommand is null || IsLoopbackBrowser(http))
      return status;
    // Don't offer paste-as-root instructions over Urd's unauthenticated LAN HTTP origin.
    return status with {
      SetupCommand = null,
      Message = "Open Urd on the host or through an SSH tunnel to copy the Linux credential setup command."
    };
  }

  private static bool IsLoopbackBrowser(HttpContext http) {
    IPAddress? peer = http.Connection.RemoteIpAddress;
    if (peer?.IsIPv4MappedToIPv6 == true)
      peer = peer.MapToIPv4();
    return peer is not null && IPAddress.IsLoopback(peer) && http.Request.Host.Host == "127.0.0.1";
  }
}
