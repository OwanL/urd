using System.ComponentModel;
using Microsoft.Playwright;
using Urd.Core.Tools;

namespace Urd.Server;

internal sealed class BrowserLoginFill(IBrowserLoginStore store) : IBrowserLoginFill {
  public async Task<string> FillAsync(IPage page, string origin, CancellationToken cancellation) {
    if (BrowserLoginOrigin.FromUrl(origin) != origin || BrowserLoginOrigin.FromUrl(page.Url) != origin)
      return "site-changed";
    if (page.IsClosed || BrowserInteraction.For(page).PendingDialog is not null)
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
  internal static bool IsUnavailable(Exception error) =>
      error is PlaywrightException or TimeoutException or Win32Exception or InvalidDataException or ArgumentException;
}
