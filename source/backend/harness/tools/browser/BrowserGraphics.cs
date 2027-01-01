using System.Text.Json;
using Microsoft.Playwright;

namespace Urd.Core.Tools;

internal sealed record BrowserSoftwareRendering(bool Compositing, bool WebGL);

internal static class BrowserGraphics {
  // Check the shared browser, not individual pages or the temporary user-agent probe.
  internal static async Task ReportFallbackAsync(IBrowser browser, Action<BrowserSoftwareRendering> report) {
    try {
      ICDPSession session = await browser.NewBrowserCDPSessionAsync();
      try {
        var info = await session.SendAsync("SystemInfo.getInfo").WaitAsync(TimeSpan.FromSeconds(5));
        if (info is { } result && Fallback(result) is { } fallback)
          report(fallback);
      } finally {
        await session.DetachAsync();
      }
    } catch (Exception) {
      // Best effort, including during shutdown. Never log raw CDP data or the command line.
    }
  }

  internal static BrowserSoftwareRendering? Fallback(JsonElement info) {
    JsonElement gpu = Property(info, "gpu");
    JsonElement features = Property(gpu, "featureStatus");
    bool compositing = Software(features, "gpu_compositing");
    bool webGL = Software(features, "webgl");
    // A software driver can expose an enabled graphics API, even through Vulkan.
    JsonElement renderer = Property(Property(gpu, "auxAttributes"), "glRenderer");
    if (renderer.ValueKind == JsonValueKind.String && renderer.GetString() is { } name) {
      webGL |= name.Contains("SwiftShader", StringComparison.OrdinalIgnoreCase)
          || name.Contains("llvmpipe", StringComparison.OrdinalIgnoreCase)
          || name.Contains("softpipe", StringComparison.OrdinalIgnoreCase)
          || name.Contains("Microsoft Basic Render Driver", StringComparison.OrdinalIgnoreCase);
    }
    return compositing || webGL ? new(compositing, webGL) : null;
  }

  private static bool Software(JsonElement features, string key) => Property(features, key) is { ValueKind: JsonValueKind.String } value
      && value.GetString() is "disabled_software" or "unavailable_software";

  private static JsonElement Property(JsonElement parent, string key) =>
      parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(key, out JsonElement value) ? value : default;
}
