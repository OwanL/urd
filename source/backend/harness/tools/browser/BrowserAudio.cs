using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Playwright;
using Urd.Core.Concurrency;

namespace Urd.Core.Tools;

// One capture per source page, with an independent WebRTC peer for each listening viewer.
// Extension pages have no opener and never enter the chat's page registry.
internal sealed class BrowserAudio {
  // Derived from the public key in audio/manifest.json so moving the app doesn't change it.
  private const string ExtensionId = "gdoemngkmeancihlkdhgiimcifofjkpa";
  private const string RelayUrl = $"chrome-extension://{ExtensionId}/audio.html";
  private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
  private static readonly ConditionalWeakTable<IPage, BrowserAudio> captures = new();
  private static readonly ConditionalWeakTable<IBrowserContext, AsyncLock> activations = new();
  private readonly AsyncLock gate = new();
  private readonly HashSet<Guid> listeners = [];
  private IPage? relay;

  internal static Task<string> StartAsync(IPage page, Guid listenerId, string offer, CancellationToken cancellation) =>
      captures.GetValue(page, static _ => new()).ListenAsync(page, listenerId, offer, cancellation);

  internal static Task StopAsync(IPage page, Guid listenerId) => captures.TryGetValue(page, out BrowserAudio? capture)
      ? capture.RemoveAsync(listenerId) : Task.CompletedTask;

  private async Task<string> ListenAsync(IPage page, Guid listenerId, string offer, CancellationToken cancellation) {
    using var lease = await gate.AcquireAsync(cancellation);
    try {
      if (relay is null || relay.IsClosed) {
        listeners.Clear();
        relay = await OpenAsync(page, cancellation);
      }
      cancellation.ThrowIfCancellationRequested();
      string answer = await relay.EvaluateAsync<string>("request => listen(request)", new { id = listenerId.ToString(), offer })
          .WaitAsync(Timeout, cancellation);
      listeners.Add(listenerId);
      return answer;
    } catch {
      await DisconnectAsync(listenerId);
      throw;
    }
  }

  private async Task RemoveAsync(Guid listenerId) {
    using var lease = await gate.AcquireAsync();
    if (listeners.Remove(listenerId))
      await DisconnectAsync(listenerId);
  }

  private async Task DisconnectAsync(Guid listenerId) {
    if (relay is not { } live)
      return;
    if (listeners.Count > 0) {
      try {
        await live.EvaluateAsync("id => stop(id)", listenerId.ToString()).WaitAsync(Timeout);
        return;
      } catch (Exception error) when (error is PlaywrightException or TimeoutException) {
        // Fail closed rather than leaving a peer transmitting without a viewer.
      }
    }
    relay = null;
    listeners.Clear();
    await BrowserHost.CloseQuietlyAsync(live);
  }

  private static async Task<IPage> OpenAsync(IPage page, CancellationToken cancellation) {
    // Chrome grants tabCapture on the active tab. Serialize only the activation and grant,
    // not page input, streaming, or peer negotiation. The extension separately verifies the
    // page target ID, so a popup or another chat stealing focus cannot redirect the capture.
    var activation = activations.GetValue(page.Context, static _ => new());
    using var lease = await activation.AcquireAsync(cancellation);
    IPage? output = null;
    try {
      output = await page.Context.NewPageAsync();
      await output.GotoAsync(RelayUrl, new() { Timeout = (float)Timeout.TotalMilliseconds }).WaitAsync(cancellation);
      if (output.Url != RelayUrl)
        throw new InvalidOperationException("Browser audio extension unavailable.");
      string pageId = await GrantAsync(page, cancellation);
      await output.EvaluateAsync("pageId => capture(pageId)", pageId).WaitAsync(Timeout, cancellation);
      return output;
    } catch {
      if (output is not null)
        await BrowserHost.CloseQuietlyAsync(output);
      throw;
    }
  }

  private static async Task<string> GrantAsync(IPage page, CancellationToken cancellation) {
    IBrowser browser = page.Context.Browser ?? throw new InvalidOperationException("Browser unavailable.");
    ICDPSession source = await page.Context.NewCDPSessionAsync(page);
    string? pageId;
    try {
      JsonElement? target = await source.SendAsync("Target.getTargetInfo").WaitAsync(Timeout, cancellation);
      pageId = target?.GetProperty("targetInfo").GetProperty("targetId").GetString();
    } finally {
      await source.DetachAsync().WaitAsync(Timeout, CancellationToken.None);
    }
    ICDPSession session = await browser.NewBrowserCDPSessionAsync();
    try {
      await page.BringToFrontAsync().WaitAsync(Timeout, cancellation);
      JsonElement? result = await session.SendAsync("Target.getTargets", new Dictionary<string, object> {
        ["filter"] = new[] { new { type = "tab" } }
      }).WaitAsync(Timeout, cancellation);
      JsonElement? tab = result?.GetProperty("targetInfos").EnumerateArray().FirstOrDefault(info =>
          info.TryGetProperty("embedderData", out JsonElement data) && data.TryGetProperty("tabActive", out JsonElement active) && active.GetBoolean());
      if (pageId is null || tab is not { ValueKind: JsonValueKind.Object })
        throw new InvalidOperationException("Browser tab unavailable.");
      await session.SendAsync("Extensions.triggerAction", new Dictionary<string, object> {
        ["id"] = ExtensionId, ["targetId"] = tab.Value.GetProperty("targetId").GetString()!
      }).WaitAsync(Timeout, cancellation);
      return pageId;
    } finally {
      await session.DetachAsync().WaitAsync(Timeout, CancellationToken.None);
    }
  }
}
