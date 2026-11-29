using System.ComponentModel;
using System.Text.Json;
using Microsoft.Playwright;
using Urd.Core.Sessions;
using Urd.Core.Tools;

namespace Urd.Server;

internal static class BrowserLoginRoutes {
  internal static void MapBrowserLogins(this IEndpointRouteBuilder app, SessionManager sessions,
      Func<Uri?>? viewerOrigin, IBrowserLoginStore? store) {
    app.MapPost("/api/sessions/{primaryId:guid}/browser/{pageId:guid}/login",
        (HttpContext http, Guid primaryId, Guid pageId) => ChangeAsync(http, sessions, primaryId, pageId, viewerOrigin?.Invoke(), store));
  }

  private static async Task<IResult> ChangeAsync(HttpContext http, SessionManager sessions, Guid primaryId, Guid pageId,
      Uri? viewerOrigin, IBrowserLoginStore? store) {
    if (!LanHostingRoutes.IsLocal(http, viewerOrigin))
      return Results.StatusCode(StatusCodes.Status403Forbidden);
    if (store is null || sessions.BrowserHost is not { } host)
      return Results.NotFound();
    CancellationToken cancellation = http.RequestAborted;
    IReadOnlyList<Guid>? owners = await sessions.BrowserViewerOwnersAsync(primaryId, cancellation);
    BrowserPage<IPage>? page = owners?.Select(owner => host.Pages.Get(owner, pageId)).FirstOrDefault(found => found is not null);
    if (page is null || page.Page.IsClosed)
      return Results.NotFound();

    LoginRequest? request;
    try {
      if (!http.Request.HasJsonContentType())
        return Results.BadRequest();
      request = await http.Request.ReadFromJsonAsync<LoginRequest>(cancellation);
    } catch (JsonException) {
      return Results.BadRequest();
    }
    if (request is not { Origin: { } origin, Action: "save" or "fill" or "forget" } || HttpsOrigin(origin) != origin)
      return Results.BadRequest();
    if (HttpsOrigin(page.Page.Url) != origin)
      return Status("site-changed");
    if (BrowserInteraction.For(page.Page).PendingDialog is not null)
      return Status("unavailable");

    cancellation.ThrowIfCancellationRequested();
    try {
      return Status(request.Action switch {
        "save" => await SaveAsync(store, page.Page, origin, cancellation),
        "fill" => await FillAsync(store, page.Page, origin, cancellation),
        _ => store.Forget(origin) ? "forgotten" : "not-saved"
      });
    } catch (Exception error) when (error is PlaywrightException or TimeoutException or Win32Exception or InvalidDataException or ArgumentException) {
      // Browser and vault errors can include values observed on the page. The response only carries status.
      return Status("unavailable");
    }
  }

  private static async Task<string> SaveAsync(IBrowserLoginStore store, IPage page, string origin, CancellationToken cancellation) {
    BrowserLoginRead login = await BrowserLoginForm.ReadAsync(page, origin, cancellation);
    if (login.Status != "saved")
      return login.Status;
    if (login is not { Username: { } username, Password: { } password })
      return "unavailable";
    cancellation.ThrowIfCancellationRequested();
    store.Save(origin, new BrowserLogin(username, password));
    return "saved";
  }

  private static async Task<string> FillAsync(IBrowserLoginStore store, IPage page, string origin, CancellationToken cancellation) {
    BrowserLogin? login = store.Read(origin);
    if (login is null)
      return "not-saved";
    return await BrowserLoginForm.FillAsync(page, origin, login.Username, login.Password, cancellation);
  }

  private static string? HttpsOrigin(string url) {
    if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0)
      return null;
    string host = uri.HostNameType == UriHostNameType.IPv6 ? $"[{uri.IdnHost.Trim('[', ']')}]" : uri.IdnHost;
    return uri.IsDefaultPort ? $"https://{host}" : $"https://{host}:{uri.Port}";
  }

  private static IResult Status(string status) => Results.Ok(new { status });

  private sealed record LoginRequest(string? Action, string? Origin);
}
