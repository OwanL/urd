using System.Runtime.CompilerServices;
using Microsoft.Playwright;
using Urd.Core.Tools;

namespace Urd.Server;

// Holds at most one short-lived offer per viewed page. Only the offer's identity goes to the viewer.
internal sealed class BrowserLoginPrompts(IBrowserLoginStore store) {
  private readonly ConditionalWeakTable<IPage, PagePrompts> pages = new();

  internal async Task<IDisposable> WatchAsync(IPage page, Action changed, Action<string> submitted,
      CancellationToken cancellation) {
    PagePrompts prompts = pages.GetValue(page, _ => new PagePrompts(store, changed, submitted));
    return await prompts.WatchAsync(page, cancellation);
  }

  internal Offer? Current(IPage page) => pages.TryGetValue(page, out PagePrompts? prompts)
      ? prompts.Current(BrowserLoginOrigin.FromUrl(page.Url)) : null;

  internal bool Dismiss(IPage page, Guid id, string origin) => pages.TryGetValue(page, out PagePrompts? prompts)
      && prompts.Take(id, origin, saveOnly: false) is not null;

  internal void DismissFill(IPage page, string origin) {
    if (pages.TryGetValue(page, out PagePrompts? prompts))
      prompts.ClearFill(origin);
  }

  internal string Save(IPage page, Guid id, string origin) {
    if (!pages.TryGetValue(page, out PagePrompts? prompts) || prompts.Take(id, origin, saveOnly: true)?.Login is not { } login)
      return "prompt-expired";
    if (store.Contains(origin))
      return "unavailable";
    store.Save(origin, login);
    return "saved";
  }

  internal sealed record Offer(Guid Id, string Kind, string Origin);

  private sealed record Pending(Offer Offer, BrowserLogin? Login, DateTimeOffset Until);

  private sealed class PagePrompts(IBrowserLoginStore store, Action changed, Action<string> submitted) {
    private static readonly TimeSpan SaveLifetime = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan FillLifetime = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MinimumOfferInterval = TimeSpan.FromMilliseconds(250);
    private readonly Lock gate = new();
    private Pending? pending;
    private Timer? expiry;
    private Task? installing;
    private int watchers;
    private bool closed;
    private DateTimeOffset lastFocus;
    private DateTimeOffset lastSubmit;

    internal async Task<IDisposable> WatchAsync(IPage page, CancellationToken cancellation) {
      Task ready;
      lock (gate) {
        watchers++;
        ready = installing ??= InstallAsync(page);
      }
      var lease = new WatchLease(this);
      try {
        // Prompt setup must not stop viewers from opening a stalled or modal page.
        await ready.WaitAsync(TimeSpan.FromSeconds(1), cancellation);
        return lease;
      } catch (TimeoutException) {
        return lease;
      } catch {
        lease.Dispose();
        throw;
      }
    }

    internal Offer? Current(string? origin) {
      lock (gate) {
        if (pending is not { } offer || offer.Until <= DateTimeOffset.UtcNow)
          return null;
        return offer.Login is not null || offer.Offer.Origin == origin ? offer.Offer : null;
      }
    }

    internal Pending? Take(Guid id, string origin, bool saveOnly) {
      Pending? taken;
      lock (gate) {
        taken = pending;
        if (taken is null || taken.Until <= DateTimeOffset.UtcNow || taken.Offer.Id != id || taken.Offer.Origin != origin ||
            (saveOnly && taken.Login is null))
          return null;
        Clear();
      }
      changed();
      return taken;
    }

    private async Task InstallAsync(IPage page) {
      await Task.Yield();
      page.Close += OnClose;
      if (page.IsClosed) {
        OnClose(page, page);
        return;
      }
      try {
        await BrowserLoginForm.WatchAsync(page, Observe);
      } catch (Exception error) when (error is PlaywrightException or TimeoutException) {
        // The manual login actions remain usable if instrumentation can't be installed.
      }
    }

    private void Observe(BrowserLoginEvent observed) {
      bool submit = observed.Kind == "submit";
      DateTimeOffset now = DateTimeOffset.UtcNow;
      lock (gate) {
        if (closed || watchers == 0 || !store.IsAvailable)
          return;
        ref DateTimeOffset lastOffer = ref (submit ? ref lastSubmit : ref lastFocus);
        if (now - lastOffer < MinimumOfferInterval)
          return;
        lastOffer = now;
      }

      bool saved;
      try {
        saved = store.Contains(observed.Origin);
      } catch (Exception error) when (BrowserLogins.IsUnavailable(error)) {
        return;
      }
      if (submit)
        submitted(observed.Origin);
      if (submit && saved) {
        ClearFill(observed.Origin);
        return;
      }
      if (!submit && !saved)
        return;
      BrowserLogin? login = null;
      if (submit) {
        if (observed is not { Username: { } username, Password: { } password })
          return;
        login = new BrowserLogin(username, password);
      }
      lock (gate) {
        if (closed || watchers == 0 || (!submit && pending is { Login: not null }))
          return;
        if (!submit && pending?.Offer.Origin == observed.Origin)
          return;
        TimeSpan lifetime = submit ? SaveLifetime : FillLifetime;
        pending = new Pending(new Offer(Guid.NewGuid(), submit ? "save" : "fill", observed.Origin), login, now + lifetime);
        expiry ??= new Timer(Expire);
        expiry.Change(lifetime, Timeout.InfiniteTimeSpan);
      }
      changed();
    }

    internal void ClearFill(string origin) {
      lock (gate) {
        if (pending is not { Login: null } || pending.Offer.Origin != origin)
          return;
        Clear();
      }
      changed();
    }

    private void Expire(object? _) {
      lock (gate) {
        if (pending is not { } offer)
          return;
        TimeSpan remaining = offer.Until - DateTimeOffset.UtcNow;
        if (remaining > TimeSpan.Zero) {
          expiry?.Change(remaining, Timeout.InfiniteTimeSpan);
          return;
        }
        Clear();
      }
      changed();
    }

    private void OnClose(object? sender, IPage page) {
      page.Close -= OnClose;
      lock (gate) {
        closed = true;
        Clear();
      }
    }

    // Caller holds the gate.
    private void Clear() {
      pending = null;
      expiry?.Dispose();
      expiry = null;
    }

    private sealed class WatchLease(PagePrompts owner) : IDisposable {
      private PagePrompts? prompts = owner;

      public void Dispose() {
        if (Interlocked.Exchange(ref prompts, null) is not { } current)
          return;
        lock (current.gate)
          current.watchers--;
      }
    }
  }
}
