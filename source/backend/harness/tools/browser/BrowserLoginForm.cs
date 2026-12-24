using System.Text.Json;
using Microsoft.Playwright;

namespace Urd.Core.Tools;

internal sealed record BrowserLoginRead(string Status, string? Username, string? Password) {
  public override string ToString() => $"BrowserLoginRead {{ Status = {Status} }}";
}

internal sealed record BrowserLoginEvent(string Kind, string Origin, string? Username, string? Password) {
  public override string ToString() => $"BrowserLoginEvent {{ Kind = {Kind}, Origin = {Origin} }}";
}

internal static class BrowserLoginForm {
  private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(4);

  // Selection is intentionally conservative and shared with the observer. Never select a form
  // that has more than one visible password or could submit to a different origin.
  private const string Selection = """
    () => {
      const writable = input => {
        if (input.matches(':disabled') || input.readOnly || !input.checkVisibility({
          opacityProperty: true, visibilityProperty: true, contentVisibilityAuto: true
        })) return false;
        const { width, height } = input.getBoundingClientRect();
        return width > 0 && height > 0;
      };
      const passwords = [...document.querySelectorAll('input')].filter(input => input.type === 'password' && writable(input));
      if (passwords.length !== 1) return null;
      const secret = passwords[0];
      const form = secret.closest('form');
      const sameOrigin = url => URL.canParse(url, document.baseURI) && new URL(url, document.baseURI).origin === location.origin;
      if (!form || secret.form !== form || !sameOrigin(form.action)) return null;
      const hasForeignSubmitter = [...document.querySelectorAll('button[formaction], input[formaction]')].some(control =>
        control.form === form && (control.type === 'submit' || control.type === 'image') && !sameOrigin(control.formAction));
      if (hasForeignSubmitter) return null;
      const inputs = [...form.elements].filter(input => input instanceof HTMLInputElement);
      const formPasswords = inputs.filter(input => input.type === 'password');
      if (formPasswords.length !== 1 || formPasswords.some(input =>
          input.autocomplete.toLowerCase().split(/\s+/).includes('new-password'))) return null;
      const candidates = inputs.filter(input => form.contains(input)
        && (input.type === 'text' || input.type === 'email') && writable(input));
      const explicit = candidates.filter(input => input.autocomplete.toLowerCase().split(/\s+/)
        .some(token => token === 'username' || token === 'email'));
      const names = explicit.length ? explicit : candidates;
      return names.length === 1 ? { name: names[0], secret, form } : null;
    }
    """;

  private static readonly string Script = """
    ({ origin, expiresAt, fill, username, password }) => {
      if (Date.now() >= expiresAt) return { status: 'unavailable' };
      if (window.origin !== origin || location.origin !== origin) return { status: 'site-changed' };
      const select = SELECT;
      const fields = select();
      if (!fields) return { status: 'no-form' };
      const { name, secret } = fields;
      if (!fill) {
        if (!name.value || !secret.value || name.value.length > 512 || secret.value.length > 1024) return { status: 'empty-form' };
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
    """.Replace("SELECT", Selection, StringComparison.Ordinal);

  // Init script plus immediate install covers the existing document and navigation races. The
  // per-document sentinel keeps re-installation harmless, while the binding rejects subframes.
  private static readonly string Observer = """
    () => {
      const binding = BINDING;
      if (window !== window.top || window.__urdLoginObserverInstalled) return;
      Object.defineProperty(window, '__urdLoginObserverInstalled', { value: true });
      const select = SELECT;
      const send = payload => { try { window[binding](payload).catch(() => {}); } catch {} };
      document.addEventListener('click', e => {
        try {
          if (!e.isTrusted || (location.protocol !== 'http:' && location.protocol !== 'https:') || window.origin !== location.origin) return;
          if (!(e.target instanceof HTMLInputElement) || !['text', 'email', 'password'].includes(e.target.type)) return;
          const fields = select();
          if (fields && (e.target === fields.name || e.target === fields.secret))
            send({ kind: 'focus', origin: location.origin });
        } catch {}
      }, true);
      document.addEventListener('submit', e => {
        try {
          if (!e.isTrusted || (location.protocol !== 'http:' && location.protocol !== 'https:') || window.origin !== location.origin) return;
          const fields = select();
          if (!fields || e.target !== fields.form) return;
          const { value: username } = fields.name;
          const { value: password } = fields.secret;
          if (!username || !password || username.length > 512 || password.length > 1024) return;
          send({ kind: 'submit', origin: location.origin, username, password });
        } catch {}
      }, true);
    }
    """.Replace("SELECT", Selection, StringComparison.Ordinal);

  internal static async Task WatchAsync(IPage page, Action<BrowserLoginEvent> observed) {
    string binding = "__urdLoginObserved_" + Guid.NewGuid().ToString("N");
    await page.ExposeBindingAsync(binding, (BindingSource source, JsonElement payload) => {
      try {
        if (source.Frame != page.MainFrame) return Task.CompletedTask;
        string? kind = payload.GetProperty("kind").GetString();
        string? passed = payload.GetProperty("origin").GetString();
        string? origin = BrowserLoginOrigin.FromUrl(source.Frame.Url);
        if (kind is not ("focus" or "submit") || origin == null || passed == null ||
            !string.Equals(origin, passed, StringComparison.OrdinalIgnoreCase)) return Task.CompletedTask;
        if (kind == "focus") {
          observed(new(kind, origin, null, null));
        } else {
          string? username = payload.GetProperty("username").GetString();
          string? password = payload.GetProperty("password").GetString();
          if (username is { Length: > 0 and <= 512 } && password is { Length: > 0 and <= 1024 })
            observed(new(kind, origin, username, password));
        }
      } catch { /* Do not leak values or page-controlled errors into diagnostics. */ }
      return Task.CompletedTask;
    });
    string install = Observer.Replace("BINDING", JsonSerializer.Serialize(binding), StringComparison.Ordinal);
    await page.AddInitScriptAsync($"({install})();").ConfigureAwait(false);
    try { await page.EvaluateAsync(install).ConfigureAwait(false); }
    catch (PlaywrightException) { /* The init script covers a navigation racing this install. */ }
  }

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
