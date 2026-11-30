using System.Text.Json;
using Microsoft.Playwright;
using Urd.Core.Sessions;
using Urd.Core.Tools;

namespace Urd.Server;

internal static class BrowserLoginRoutes {
  internal static void MapBrowserLogins(this IEndpointRouteBuilder app, SessionManager sessions,
      Func<Uri?>? viewerOrigin, IBrowserLoginStore? store, BrowserLoginPrompts? prompts) {
    BrowserLoginFill? fill = store is null ? null : new BrowserLoginFill(store);
    app.MapPost("/api/sessions/{primaryId:guid}/browser/{pageId:guid}/login", (HttpContext http, Guid primaryId, Guid pageId) =>
        ChangeAsync(http, sessions, primaryId, pageId, viewerOrigin?.Invoke(), store, fill, prompts));
  }

  private static async Task<IResult> ChangeAsync(HttpContext http, SessionManager sessions, Guid primaryId, Guid pageId,
      Uri? viewerOrigin, IBrowserLoginStore? store, BrowserLoginFill? fill, BrowserLoginPrompts? prompts) {
    if (!LanHostingRoutes.IsLocal(http, viewerOrigin))
      return Results.StatusCode(StatusCodes.Status403Forbidden);
    if (store is null || fill is null || sessions.BrowserHost is not { } host)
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
    if (request is not { Origin: { } origin, Action: "save" or "fill" or "forget" or "save-prompt" or "dismiss-prompt" }
        || BrowserLoginOrigin.FromUrl(origin) != origin)
      return Results.BadRequest();

    cancellation.ThrowIfCancellationRequested();
    try {
      if (request.Action is "save-prompt" or "dismiss-prompt") {
        // The approved offer identifies the form's origin, even after sign-in redirects the tab.
        if (request.PromptId is not { } promptId || prompts is null)
          return Results.BadRequest();
        if (request.Action == "save-prompt")
          return Status(prompts.Save(page.Page, promptId, origin));
        return Status(prompts.Dismiss(page.Page, promptId, origin) ? "dismissed" : "prompt-expired");
      }
      if (BrowserLoginOrigin.FromUrl(page.Page.Url) != origin)
        return Status("site-changed");
      if (BrowserInteraction.For(page.Page).PendingDialog is not null)
        return Status("unavailable");
      if (request.Action is "fill" or "forget")
        prompts?.DismissFill(page.Page, origin);
      return Status(request.Action switch {
        "save" => await SaveAsync(store, page.Page, origin, cancellation),
        "fill" => await fill.FillAsync(page.Page, origin, cancellation),
        _ => store.Forget(origin) ? "forgotten" : "not-saved"
      });
    } catch (Exception error) when (BrowserLoginFill.IsUnavailable(error)) {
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

  private static IResult Status(string status) => Results.Ok(new { status });

  private sealed record LoginRequest(string? Action, string? Origin, Guid? PromptId = null);
}
