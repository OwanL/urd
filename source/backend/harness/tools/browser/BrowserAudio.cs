using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Playwright;
using Urd.Core.Concurrency;

namespace Urd.Core.Tools;

// Captures each source page in a private extension page, then fans out bounded audio blocks.
internal sealed class BrowserAudio(IPage source) {
  private const string ExtensionId = "gdoemngkmeancihlkdhgiimcifofjkpa";
  private const string ExtensionOrigin = $"chrome-extension://{ExtensionId}";
  private const string RelayUrl = $"{ExtensionOrigin}/audio.html";
  private const int BlockBytes = 960;
  private const int EncodedBlockCharacters = 1280;
  private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
  private static readonly ConditionalWeakTable<IPage, BrowserAudio> captures = new();
  private static readonly ConditionalWeakTable<IBrowserContext, AsyncLock> activations = new();

  private readonly AsyncLock gate = new();
  private readonly HashSet<Subscription> subscriptions = [];
  private IPage? relay;
  private EventHandler<IPage>? closed;

  internal static Task<IAsyncDisposable> ListenAsync(IPage page, Action<byte[]?> receive, CancellationToken cancellation) {
    ArgumentNullException.ThrowIfNull(page);
    ArgumentNullException.ThrowIfNull(receive);
    cancellation.ThrowIfCancellationRequested();
    return captures.GetValue(page, static source => new BrowserAudio(source)).ListenAsync(receive, cancellation);
  }

  private async Task<IAsyncDisposable> ListenAsync(Action<byte[]?> receive, CancellationToken cancellation) {
    using var lease = await gate.AcquireAsync(cancellation);
    cancellation.ThrowIfCancellationRequested();
    if (source.IsClosed)
      throw new InvalidOperationException("The source page is closed.");
    if (relay is { IsClosed: true })
      await CloseAsync();
    if (relay is null) {
      try {
        await OpenAsync(cancellation);
      } catch {
        await CloseAsync();
        throw;
      }
    }
    var subscription = new Subscription(this, receive);
    subscriptions.Add(subscription);
    return subscription;
  }

  private async Task OpenAsync(CancellationToken cancellation) {
    // Chrome grants tabCapture on the foreground tab. Serialize grants, then verify
    // the actual page ID in the extension: losing focus must never redirect capture.
    var activation = activations.GetValue(source.Context, static _ => new());
    using var lease = await activation.AcquireAsync(cancellation);
    // Always take ownership of a late page so cancellation can't orphan it.
    IPage output = await source.Context.NewPageAsync();
    relay = output;
    cancellation.ThrowIfCancellationRequested();
    closed = (_, _) => ObserveFailure(FailAsync(output));
    source.Close += closed;
    output.Close += closed;
    const string binding = "publishTabAudio";
    await output.ExposeBindingAsync(binding, (BindingSource caller, JsonElement payload) =>
        ReceiveAsync(output, caller, payload)).WaitAsync(Timeout, cancellation);
    await output.GotoAsync(RelayUrl, new() { Timeout = (float)Timeout.TotalMilliseconds }).WaitAsync(cancellation);
    if (output.Url != RelayUrl)
      throw new InvalidOperationException("Browser audio extension unavailable.");
    string pageId = await GrantAsync(source, cancellation);
    await output.EvaluateAsync("({pageId, binding}) => capture(pageId, binding)", new { pageId, binding })
        .WaitAsync(Timeout, cancellation);
    cancellation.ThrowIfCancellationRequested();
    if (source.IsClosed || output.IsClosed)
      throw new InvalidOperationException("Browser audio capture ended while starting.");
  }

  private async Task ReceiveAsync(IPage output, BindingSource caller, JsonElement payload) {
    using var lease = await gate.AcquireAsync();
    if (relay != output || caller.Page != output || caller.Frame != output.MainFrame
        || caller.Frame.Url != RelayUrl)
      return;
    byte[] samples = new byte[BlockBytes];
    if (payload.ValueKind != JsonValueKind.String || payload.GetString() is not { Length: EncodedBlockCharacters } encoded
        || !Convert.TryFromBase64String(encoded, samples, out int length) || length != BlockBytes) {
      await CloseAsync();
      return;
    }
    // All listeners see the same read-only block. Each viewer frames it for its own socket.
    foreach (Subscription subscription in subscriptions)
      subscription.Receive(samples);
  }

  private async Task RemoveAsync(Subscription subscription) {
    using var lease = await gate.AcquireAsync();
    if (subscriptions.Remove(subscription) && subscriptions.Count == 0)
      await CloseAsync();
  }

  private async Task FailAsync(IPage output) {
    using var lease = await gate.AcquireAsync();
    if (relay == output)
      await CloseAsync();
  }

  // Caller holds the gate. Any remaining subscribers lost their audio unexpectedly.
  private async Task CloseAsync() {
    if (relay is not { } output)
      return;
    relay = null;
    source.Close -= closed;
    output.Close -= closed;
    closed = null;
    foreach (Subscription subscription in subscriptions)
      subscription.Receive(null);
    subscriptions.Clear();
    if (!output.IsClosed)
      await BrowserHost.CloseQuietlyAsync(output);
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

  private static void ObserveFailure(Task pending) => _ = pending.ContinueWith(task => { _ = task.Exception; }, CancellationToken.None,
      TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

  private sealed class Subscription(BrowserAudio capture, Action<byte[]?> receive) : IAsyncDisposable {
    public void Receive(byte[]? samples) => receive(samples);
    public ValueTask DisposeAsync() => new(capture.RemoveAsync(this));
  }
}
