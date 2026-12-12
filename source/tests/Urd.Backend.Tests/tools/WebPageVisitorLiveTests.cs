using Microsoft.Playwright;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

[Trait("Category", "LiveWeb")]
public sealed class WebPageVisitorLiveTests {
  [Fact]
  public async Task HtmlNavigationCapturesTheRenderedPage() {
    if (Environment.GetEnvironmentVariable("URD_TEST_LIVE_WEB") != "1")
      return;

    await using var browser = new WebBrowser(Environment.GetEnvironmentVariable("URD_TEST_BROWSER_CACHE"));
    const string url = "https://fixture.example/page";
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
    WebPageVisit visit = await browser.WithPageAsync(async (page, cancellation) => {
      await page.RouteAsync(url, route => route.FulfillAsync(new RouteFulfillOptions {
        ContentType = "text/html",
        Body = """
          <!doctype html><html><head><title>Fixture page</title></head><body><main></main>
          <script>document.querySelector("main").textContent = ["Rendered", "fixture"].join(" ");</script></body></html>
          """
      }));
      return await WebPageVisitor.VisitAsync(page, url, cancellation);
    }, deadline.Token);

    Assert.Equal(url, visit.FinalUrl);
    Assert.Equal(200, visit.StatusCode);
    Assert.Equal("Fixture page", visit.Title);
    Assert.NotNull(visit.Html);
    Assert.Contains("<main>Rendered fixture</main>", visit.Html, StringComparison.Ordinal);
    Assert.True(visit.TextSettled);
  }
}
