using System.Runtime.CompilerServices;
using Microsoft.Playwright;

namespace Urd.Core.Tools;

internal sealed partial class BrowserHost {
  private sealed record DirectVisit(string Origin, Guid Input, string? Name);
  private readonly ConditionalWeakTable<IPage, DirectVisit> visits = new();

  // Goto's response belongs to the requested main document, not a frame, popup or
  // background request. Don't credit a redirect target or a replacement document.
  internal async Task ObserveVisitAsync(HarnessToolContext context, IPage page, string url, IResponse? response) {
    if (Sites is null)
      return;
    visits.Remove(page);
    try {
      BrowserInteraction interaction = BrowserInteraction.For(page);
      int document = interaction.Document;
      if (response is not { Ok: true, Request.RedirectedFrom: null } || context.RequestId == Guid.Empty
          || BrowserLoginOrigin.FromUrl(url) is not { } origin || BrowserSites.IsPreview(origin)
          || BrowserLoginOrigin.FromUrl(response.Url) != origin || BrowserLoginOrigin.FromUrl(page.Url) != origin
          || context.Sessions.ReadOriginatingInput(context.RequestId) is not Guid input)
        return;
      string? name = await ReadAppNameAsync(page).ConfigureAwait(false);
      if (document != interaction.Document || page.IsClosed || BrowserLoginOrigin.FromUrl(page.Url) != origin)
        return;
      visits.AddOrUpdate(page, new(origin, input, name));
      Sites.Observe(origin, input, SiteEvidence.Visit, name);
    } catch (Exception) {
      // A locked or damaged profile must not break browsing or leak diagnostics to the page.
    }
  }

  internal void ObserveLogin(IPage page, string origin, SiteEvidence evidence) {
    if (Sites is null)
      return;
    visits.TryGetValue(page, out DirectVisit? visit);
    if (visit?.Origin != origin)
      visit = null;
    // A viewed form submission only strengthens an existing direct visit. An explicit
    // save can name the original form even if the page has since gone elsewhere.
    if (evidence == SiteEvidence.SignIn && (visit is null || BrowserLoginOrigin.FromUrl(page.Url) != origin
        || BrowserInteraction.For(page).Navigation.StatusFor(page.Url) is not (>= 200 and < 300)))
      return;
    try {
      Sites.Observe(origin, visit?.Input, evidence, visit?.Name);
    } catch (Exception) {
      // Discovery is optional and independent of the credential operation.
    }
  }

  // Only explicit application metadata. Never use the title, which often names a user or document.
  private static async Task<string?> ReadAppNameAsync(IPage page) {
    try {
      return await page.EvaluateAsync<string?>("""
          () => {
            const name = document.head?.querySelector('meta[name="application-name" i]')?.content;
            return name && name.length <= 64 ? name : null;
          }
          """).WaitAsync(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
    } catch (Exception error) when (error is PlaywrightException or TimeoutException) {
      return null;
    }
  }
}
