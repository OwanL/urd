using System.ComponentModel;
using Microsoft.Playwright;
using Urd.Core.Security;
using Urd.Core.Tools;

namespace Urd.Server;

// Both listeners and the agent share one login store and one set of offers per page.
internal sealed class BrowserLogins(IBrowserLoginStore store) : IBrowserLoginFill {
  internal BrowserLoginPrompts Prompts { get; } = new(store);
  internal bool IsAvailable => store.IsAvailable;

  internal async Task<string> SaveAsync(IPage page, string origin, CancellationToken cancellation) {
    BrowserLoginRead login = await BrowserLoginForm.ReadAsync(page, origin, cancellation);
    if (login.Status != "saved")
      return login.Status;
    if (login is not { Username: { } username, Password: { } password })
      return "unavailable";
    cancellation.ThrowIfCancellationRequested();
    store.Save(origin, new BrowserLogin(username, password));
    return "saved";
  }

  internal string Forget(string origin) => store.Forget(origin) ? "forgotten" : "not-saved";

  public async Task<string> FillAsync(IPage page, string origin, CancellationToken cancellation) {
    if (BrowserLoginOrigin.FromUrl(origin) != origin || BrowserLoginOrigin.FromUrl(page.Url) != origin)
      return "site-changed";
    if (!IsAvailable || page.IsClosed || BrowserInteraction.For(page).PendingDialog is not null)
      return "unavailable";
    cancellation.ThrowIfCancellationRequested();
    try {
      BrowserLogin? login = store.Read(origin);
      return login is null
          ? "not-saved"
          : await BrowserLoginForm.FillAsync(page, origin, login.Username, login.Password, cancellation);
    } catch (Exception error) when (IsUnavailable(error)) {
      return "unavailable";
    }
  }

  // Never echo a browser or credential store exception: it may contain sensitive values.
  internal static bool IsUnavailable(Exception error) => HttpRouteHelpers.IsStorageFailure(error) ||
      error is PlaywrightException or TimeoutException or Win32Exception or ProfileSecretException or ArgumentException;
}
