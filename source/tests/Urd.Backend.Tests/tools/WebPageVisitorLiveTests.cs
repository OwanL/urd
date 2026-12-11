using Microsoft.Playwright;
using Urd.Backend.Tests.Support;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

[Trait("Category", "LiveWeb")]
public sealed class WebPageVisitorLiveTests(LiveWebBrowser fixture) : IClassFixture<LiveWebBrowser> {
  [Fact]
  public async Task BurstOfReadsWaitsForAvailablePages() {
    if (fixture.Browser is not { } browser)
      return;

    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var release = TestAsync.Signal();
    Task<int>[] reads = Enumerable.Range(0, 12).Select(index => browser.WithPageAsync(async (_, cancellation) => {
      await release.Task.WaitAsync(cancellation);
      return index;
    }, deadline.Token)).ToArray();
    release.SetResult();
    Assert.Equal(Enumerable.Range(0, reads.Length), await Task.WhenAll(reads));
  }

  [Fact]
  public async Task HtmlNavigationCapturesTheRenderedPage() {
    if (fixture.Browser is not { } browser)
      return;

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
