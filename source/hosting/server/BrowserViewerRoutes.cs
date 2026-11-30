using System.Net.WebSockets;
using Microsoft.Playwright;
using Urd.Core.Sessions;
using Urd.Core.Tools;

namespace Urd.Server;

// Viewer access is scoped to the primary and its live, persisted descendant identities.
internal static class BrowserViewerRoutes {
  private static readonly TimeSpan TitleTimeout = TimeSpan.FromSeconds(2);

  internal static void MapBrowserViewer(this IEndpointRouteBuilder app, SessionManager sessions, Func<Uri?>? origin = null,
      IBrowserLoginStore? logins = null) {
    BrowserLoginPrompts? loginPrompts = logins is null ? null : new BrowserLoginPrompts(logins);
    app.MapBrowserLogins(sessions, origin, logins, loginPrompts);
    app.MapGet("/api/sessions/{primaryId:guid}/browser", (HttpContext http, Guid primaryId) =>
        ListAsync(http, sessions, primaryId, origin?.Invoke(), loginPrompts));
    app.MapPost("/api/sessions/{primaryId:guid}/browser/bitwarden", (HttpContext http, Guid primaryId) =>
        OpenBitwardenAsync(http, sessions, primaryId, origin?.Invoke()));
    app.MapDelete("/api/sessions/{primaryId:guid}/browser/bitwarden/{pageId:guid}", (HttpContext http, Guid primaryId, Guid pageId) =>
        CloseBitwardenAsync(http, sessions, primaryId, pageId, origin?.Invoke()));
    app.MapGet("/browser-view/{primaryId:guid}/{pageId:guid}", (HttpContext http, Guid primaryId, Guid pageId) =>
        ViewAsync(http, sessions, primaryId, pageId, origin?.Invoke(), loginPrompts));
  }

  private static async Task<IResult> ListAsync(HttpContext http, SessionManager sessions, Guid primaryId, Uri? origin,
      BrowserLoginPrompts? loginPrompts) {
    IReadOnlyList<Guid>? owners = await sessions.BrowserViewerOwnersAsync(primaryId, http.RequestAborted);
    if (owners is null)
      return Results.NotFound();
    BrowserHost? host = sessions.BrowserHost;
    bool local = LanHostingRoutes.IsLocal(http, origin);
    bool bitwarden = local && host?.BitwardenEnabled == true;
    bool savedLogins = local && host is not null && loginPrompts is not null;
    if (host is null)
      return Results.Ok(new { pages = Array.Empty<BrowserPageDto>(), bitwarden, savedLogins });

    var pages = owners.SelectMany(owner => {
      Guid? selected = host.Pages.Selected(owner)?.Id;
      return host.Pages.List(owner).Select(page => (Page: page, Active: page.Id == selected));
    }).ToArray();
    BrowserPageDto?[] details = await Task.WhenAll(pages.Select(item =>
        DescribeAsync(host, item.Page, item.Active, local ? loginPrompts : null, http.RequestAborted)));
    return Results.Ok(new { pages = details.OfType<BrowserPageDto>().ToArray(), bitwarden, savedLogins });
  }

  private static async Task<IResult> OpenBitwardenAsync(HttpContext http, SessionManager sessions, Guid primaryId, Uri? origin) {
    if (!LanHostingRoutes.IsLocal(http, origin))
      return Results.StatusCode(StatusCodes.Status403Forbidden);
    BrowserHost? host = sessions.BrowserHost;
    if (host?.BitwardenEnabled != true || !await sessions.CanOpenBrowserVaultAsync(primaryId, http.RequestAborted))
      return Results.NotFound();
    // A dispatched open outlives its HTTP request so it can always reconcile with session closure.
    BrowserPage<IPage> page = await host.OpenBitwardenAsync(primaryId, CancellationToken.None);
    bool admissible;
    try {
      admissible = await sessions.CanOpenBrowserVaultAsync(primaryId, CancellationToken.None);
    } catch {
      await host.CloseBitwardenAsync(primaryId, page.Id);
      throw;
    }
    if (!admissible) {
      await host.CloseBitwardenAsync(primaryId, page.Id);
      return Results.NotFound();
    }
    return host.GetBitwarden(primaryId, page.Id) is null
        ? Results.NotFound()
        : Results.Ok(new BrowserPageDto(page.Id, primaryId, "Bitwarden", "", false));
  }

  private static async Task<IResult> CloseBitwardenAsync(HttpContext http, SessionManager sessions, Guid primaryId, Guid pageId, Uri? origin) {
    if (!LanHostingRoutes.IsLocal(http, origin))
      return Results.StatusCode(StatusCodes.Status403Forbidden);
    BrowserHost? host = sessions.BrowserHost;
    if (host is null || await sessions.BrowserViewerOwnersAsync(primaryId, http.RequestAborted) is null ||
        !await host.CloseBitwardenAsync(primaryId, pageId))
      return Results.NotFound();
    return Results.NoContent();
  }

  private static async Task<BrowserPageDto?> DescribeAsync(BrowserHost host, BrowserPage<IPage> page, bool active,
      BrowserLoginPrompts? loginPrompts, CancellationToken cancellation) {
    try {
      if (page.Page.IsClosed)
        return null;
      string title;
      try {
        title = await page.Page.TitleAsync().WaitAsync(TitleTimeout, cancellation);
      } catch (Exception error) when (error is PlaywrightException or TimeoutException) {
        title = "";
      }
      if (page.Page.IsClosed || host.Pages.Get(page.OwnerId, page.Id) is null)
        return null;
      return new(page.Id, page.OwnerId, title, page.Page.Url, active, loginPrompts?.Current(page.Page));
    } catch (PlaywrightException) {
      return null;
    }
  }

  private static async Task ViewAsync(HttpContext http, SessionManager sessions, Guid primaryId, Guid pageId, Uri? origin,
      BrowserLoginPrompts? loginPrompts) {
    if (!http.WebSockets.IsWebSocketRequest) {
      http.Response.StatusCode = StatusCodes.Status400BadRequest;
      return;
    }
    IReadOnlyList<Guid>? owners = await sessions.BrowserViewerOwnersAsync(primaryId, http.RequestAborted);
    BrowserHost? host = sessions.BrowserHost;
    BrowserPage<IPage>? page = host is null || owners is null ? null : owners
        .Select(owner => host.Pages.Get(owner, pageId)).FirstOrDefault(candidate => candidate is not null);
    bool local = LanHostingRoutes.IsLocal(http, origin);
    bool watchLogins = local && loginPrompts is not null && page is not null;
    if (page is null && host is not null && owners is not null && local)
      page = host.GetBitwarden(primaryId, pageId);
    if (page is null) {
      http.Response.StatusCode = StatusCodes.Status404NotFound;
      return;
    }
    using WebSocket socket = await http.WebSockets.AcceptWebSocketAsync();
    using IDisposable? watching = watchLogins ? await loginPrompts!.WatchAsync(page.Page,
        () => host!.NotifyChanged(page.OwnerId), http.RequestAborted) : null;
    await BrowserViewerStreams.Shared.RunAsync(host!, page.OwnerId, page, socket, http.RequestAborted);
  }

  private sealed record BrowserPageDto(Guid Id, Guid OwnerId, string Title, string Url, bool Active,
      BrowserLoginPrompts.Offer? LoginPrompt = null);
}
