using System.Text.Json;
using Microsoft.Playwright;
using Urd.Core.Sessions;
using Urd.Core.Tools;

namespace Urd.Server;

internal static class BrowserLoginRoutes {
  internal static void MapBrowserLogins(this IEndpointRouteBuilder app, SessionManager sessions, BrowserLogins logins) {
    app.MapPost("/api/sessions/{primaryId:guid}/browser/{pageId:guid}/login", (HttpContext http, Guid primaryId, Guid pageId) =>
        ChangeAsync(http, sessions, primaryId, pageId, logins));
  }

  private static async Task<IResult> ChangeAsync(HttpContext http, SessionManager sessions, Guid primaryId, Guid pageId,
      BrowserLogins logins) {
    if (sessions.BrowserHost is not { } host)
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
    if (!logins.IsAvailable)
      return Status("unavailable");
    BrowserLoginPrompts prompts = logins.Prompts;
    try {
      if (request.Action is "save-prompt" or "dismiss-prompt") {
        // The approved offer identifies the form's origin, even after sign-in redirects the tab.
        if (request.PromptId is not { } promptId)
          return Results.BadRequest();
        if (request.Action == "save-prompt")
          return LoginResult(prompts.Save(page.Page, promptId, origin));
        return Status(prompts.Dismiss(page.Page, promptId, origin) ? "dismissed" : "prompt-expired");
      }
      if (BrowserLoginOrigin.FromUrl(page.Page.Url) != origin)
        return Status("site-changed");
      if (BrowserInteraction.For(page.Page).PendingDialog is not null)
        return Status("unavailable");
      if (request.Action is "fill" or "forget")
        prompts.DismissFill(page.Page, origin);
      return LoginResult(request.Action switch {
        "save" => await logins.SaveAsync(page.Page, origin, cancellation),
        "fill" => await logins.FillAsync(page.Page, origin, cancellation),
        _ => logins.Forget(origin)
      });
    } catch (Exception error) when (BrowserLogins.IsUnavailable(error)) {
      return Status("unavailable");
    }

    IResult LoginResult(string status) {
      if (status is "saved" or "filled")
        host.ObserveLogin(page.Page, origin, SiteEvidence.SavedLogin);
      return Status(status);
    }
  }

  private static IResult Status(string status) => Results.Ok(new { status });

  private sealed record LoginRequest(string? Action, string? Origin, Guid? PromptId = null);
}
