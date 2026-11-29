using Microsoft.Playwright;
using Urd.Backend.Tests.Support;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

[Trait("Category", "BrowserToolLoopback")]
public sealed class BitwardenBrowserTests {
  [Fact]
  public async Task VaultPageAndExtensionWorkerBothIdentifyAsChrome() {
    using var profile = new TemporaryDatabase("urd-bitwarden-browser");
    string root = Path.GetDirectoryName(profile.Path)!;
    string extension = Path.Combine(root, "extension");
    Directory.CreateDirectory(Path.Combine(extension, "popup"));
    await File.WriteAllTextAsync(Path.Combine(extension, "manifest.json"), """
      {
        "manifest_version": 3,
        "name": "Browser identity fixture",
        "version": "1.0",
        "background": { "service_worker": "background.js" }
      }
      """);
    // Bitwarden examines navigator.userAgent both in the popup and in its background worker.
    await File.WriteAllTextAsync(Path.Combine(extension, "background.js"), """
      chrome.runtime.onMessage.addListener((message, sender, reply) => reply(navigator.userAgent));
      """);
    await File.WriteAllTextAsync(Path.Combine(extension, "popup", "index.html"), "<title>Browser identity</title>");
    await using var host = new BrowserHost(root, _ => Task.FromResult(false), extension,
        Environment.GetEnvironmentVariable("URD_TEST_BROWSER_CACHE"));
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    Guid owner = Guid.NewGuid();
    await host.OpenAsync(owner, deadline.Token);
    IPage vault = (await host.OpenBitwardenAsync(owner, deadline.Token)).Page;

    string[] agents = await vault.EvaluateAsync<string[]>("""
      async () => [navigator.userAgent, await chrome.runtime.sendMessage("browser identity")]
      """).WaitAsync(deadline.Token);

    Assert.All(agents, agent => Assert.Contains(" Chrome/", agent, StringComparison.Ordinal));
  }
}
