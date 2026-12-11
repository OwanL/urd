using Microsoft.Playwright;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

// Direct form tests share a browser, but never a context, page, or login state.
public sealed class BrowserLoginFormFixture : IAsyncLifetime {
  private IPlaywright? driver;
  private IBrowser? browser;

  public async Task InitializeAsync() {
    if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PLAYWRIGHT_DRIVER_SEARCH_PATH")))
      throw new InvalidOperationException("The agent browser requires Urd's password-redacting Playwright driver. Remove PLAYWRIGHT_DRIVER_SEARCH_PATH.");
    string cache = Path.GetFullPath(Environment.GetEnvironmentVariable("URD_TEST_BROWSER_CACHE") ?? WebBrowserInstall.DefaultCache);
    string executable = await WebBrowserInstall.EnsureAsync(cache, null, CancellationToken.None);
    driver = await Playwright.CreateAsync();
    try {
      browser = await ChromiumLaunch.WithDiagnosticsAsync(driver.Chromium.LaunchAsync(new BrowserTypeLaunchOptions {
        ExecutablePath = executable,
        ChromiumSandbox = true,
        Headless = true,
        Timeout = 12_000
      }));
    } catch {
      driver.Dispose();
      driver = null;
      throw;
    }
  }

  internal Task<IBrowserContext> NewContextAsync() => browser!.NewContextAsync(new BrowserNewContextOptions {
    ViewportSize = new ViewportSize { Width = 1280, Height = 800 },
    AcceptDownloads = true
  });

  public async Task DisposeAsync() {
    try {
      if (browser is not null)
        await browser.CloseAsync().WaitAsync(TimeSpan.FromSeconds(5));
    } finally {
      driver?.Dispose();
    }
  }
}
