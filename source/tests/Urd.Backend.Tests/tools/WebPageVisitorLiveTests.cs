using System.Text.Json;
using Microsoft.Playwright;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

[Trait("Category", "LiveWeb")]
public sealed class WebPageVisitorLiveTests {
  [Fact]
  public async Task ProxyFailureMarkersDistinguishProxyAndWebsiteResponsesThroughOutput() {
    if (Environment.GetEnvironmentVariable("URD_TEST_LIVE_WEB") != "1")
      return;

    await using var browser = new WebBrowser(Environment.GetEnvironmentVariable("URD_TEST_BROWSER_CACHE"));
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
    await Check(451, "destination", "proxy", "destination");
    await Check(451, null, "website", null);
    await Check(429, "request-limit", "proxy", "request-limit");
    await Check(502, "future-reason", "proxy", null);

    async Task Check(int status, string? marker, string source, string? reason) {
      const string url = "https://fixture.example/read";
      WebPageVisit visit = await browser.WithPageAsync(async (page, cancellation) => {
        var headers = new Dictionary<string, string> { ["content-type"] = "text/plain" };
        if (marker is not null)
          headers[WebBrowserProxyProtocol.FailureMarkerHeader] = marker;
        await page.RouteAsync(url, route => route.FulfillAsync(new RouteFulfillOptions {
          Status = status, Body = "fixture response", Headers = headers
        }));
        return await WebPageVisitor.VisitAsync(page, url, cancellation);
      }, deadline.Token);
      ToolOutput output = await new WebReadOutput(new WebReadPages()).Present(visit, url, deadline.Token);
      Assert.True(output.IsError);
      Assert.Equal(status, output.Details!.Value.GetProperty("statusCode").GetInt32());
      Assert.Equal(source, output.Details.Value.GetProperty("failureSource").GetString());
      Assert.Equal("response", output.Details.Value.GetProperty("phase").GetString());
      Assert.Equal(reason, output.Details.Value.GetProperty("reason").GetString());
    }
  }

  [Fact]
  public async Task HtmlErrorsKeepResponseMetadataWithoutReadingTheDocument() {
    if (Environment.GetEnvironmentVariable("URD_TEST_LIVE_WEB") != "1")
      return;

    await using var browser = new WebBrowser(Environment.GetEnvironmentVariable("URD_TEST_BROWSER_CACHE"));
    const string url = "https://fixture.example/missing";
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
    WebPageVisit visit = await browser.WithPageAsync(async (page, cancellation) => {
      await page.RouteAsync(url, route => route.FulfillAsync(new RouteFulfillOptions {
        Status = 404,
        ContentType = "text/html",
        Body = """
          <title>Missing page</title><body>Missing<script>
          Object.defineProperty(document.body, "innerText", { get() { throw Error("Unexpected settle check"); } });
          </script></body>
          """
      }));
      return await WebPageVisitor.VisitAsync(page, url, cancellation);
    }, deadline.Token);

    Assert.Null(visit.Html);
    ToolOutput output = await new WebReadOutput(new WebReadPages()).Present(visit, url, deadline.Token);
    Assert.True(output.IsError);
    Assert.Equal($"web_read failed: {url}\nThe website returned HTTP 404.", output.Text);
    JsonElement details = output.Details!.Value;
    Assert.Equal(url, details.GetProperty("finalUrl").GetString());
    Assert.Equal("Missing page", details.GetProperty("title").GetString());
    Assert.Equal(404, details.GetProperty("statusCode").GetInt32());
    Assert.Equal("html", details.GetProperty("kind").GetString());
    Assert.Equal("website", details.GetProperty("failureSource").GetString());
  }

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
          <script>setTimeout(() => document.querySelector("main").textContent = "Rendered fixture", 50);</script></body></html>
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
