using System.Text.Json;
using Microsoft.Playwright;

namespace Urd.Core.Tools;

internal sealed record BrowserLoginRead(string Status, string? Username, string? Password) {
  public override string ToString() => $"BrowserLoginRead {{ Status = {Status} }}";
}

internal static class BrowserLoginForm {
  private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(4);

  // Credentials are passed as an evaluation argument, never embedded in the script. The origin
  // check and all DOM access happen together in the main frame, after any navigation.
  private const string Script = """
    ({ origin, expiresAt, fill, username, password }) => {
      // Playwright might deliver a command after a modal dialog releases the page.
      if (Date.now() >= expiresAt)
        return { status: 'unavailable' };
      if (window.origin !== origin || location.origin !== origin)
        return { status: 'site-changed' };

      const writable = input => {
        if (input.matches(':disabled') || input.readOnly || !input.checkVisibility({
          opacityProperty: true, visibilityProperty: true, contentVisibilityAuto: true
        })) return false;
        const { width, height } = input.getBoundingClientRect();
        return width > 0 && height > 0;
      };
      const passwords = [...document.querySelectorAll('input')].filter(input => input.type === 'password' && writable(input));
      if (passwords.length !== 1)
        return { status: 'no-form' };
      const secret = passwords[0];
      const form = secret.closest('form');
      const sameOrigin = url => URL.canParse(url, document.baseURI) && new URL(url, document.baseURI).origin === origin;
      if (!form || secret.form !== form || !sameOrigin(form.action))
        return { status: 'no-form' };
      const hasForeignSubmitter = [...document.querySelectorAll('button[formaction], input[formaction]')].some(control =>
        control.form === form && (control.type === 'submit' || control.type === 'image') && !sameOrigin(control.formAction));
      if (hasForeignSubmitter)
        return { status: 'no-form' };
      const inputs = [...form.elements].filter(input => input instanceof HTMLInputElement);
      const formPasswords = inputs.filter(input => input.type === 'password');
      if (formPasswords.length !== 1 || formPasswords.some(input =>
          input.autocomplete.toLowerCase().split(/\s+/).includes('new-password')))
        return { status: 'no-form' };
      const candidates = inputs.filter(input => form.contains(input)
        && (input.type === 'text' || input.type === 'email') && writable(input));
      const explicit = candidates.filter(input => input.autocomplete.toLowerCase().split(/\s+/)
        .some(token => token === 'username' || token === 'email'));
      const names = explicit.length ? explicit : candidates;
      if (names.length !== 1)
        return { status: 'no-form' };
      const name = names[0];
      if (!fill) {
        if (!name.value || !secret.value || name.value.length > 512 || secret.value.length > 1024)
          return { status: 'empty-form' };
        return { status: 'saved', username: name.value, password: secret.value };
      }
      const setValue = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set;
      setValue.call(name, username);
      setValue.call(secret, password);
      for (const input of [name, secret]) {
        input.dispatchEvent(new Event('input', { bubbles: true }));
        input.dispatchEvent(new Event('change', { bubbles: true }));
      }
      return { status: 'filled' };
    }
    """;

  internal static async Task<BrowserLoginRead> ReadAsync(IPage page, string origin, CancellationToken cancellation) {
    cancellation.ThrowIfCancellationRequested();
    long expiresAt = DateTimeOffset.UtcNow.Add(Timeout).ToUnixTimeMilliseconds();
    JsonElement result = await page.EvaluateAsync<JsonElement>(Script, new { origin, expiresAt, fill = false })
        .WaitAsync(Timeout, cancellation).ConfigureAwait(false);
    string status = result.GetProperty("status").GetString()!;
    return status == "saved"
        ? new(status, result.GetProperty("username").GetString(), result.GetProperty("password").GetString())
        : new(status, null, null);
  }

  internal static async Task<string> FillAsync(IPage page, string origin, string username, string password,
      CancellationToken cancellation) {
    cancellation.ThrowIfCancellationRequested();
    long expiresAt = DateTimeOffset.UtcNow.Add(Timeout).ToUnixTimeMilliseconds();
    JsonElement result = await page.EvaluateAsync<JsonElement>(Script, new { origin, expiresAt, fill = true, username, password })
        .WaitAsync(Timeout, cancellation).ConfigureAwait(false);
    return result.GetProperty("status").GetString()!;
  }
}
