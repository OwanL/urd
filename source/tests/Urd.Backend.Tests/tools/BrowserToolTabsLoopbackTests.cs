using System.Text.RegularExpressions;
using Urd.Core.Tools;
using Xunit;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Tools;

[Trait("Category", "BrowserToolLoopback")]
[Collection(nameof(BrowserTestDriver.Pages))]
public sealed class BrowserToolTabsLoopbackTests(BrowserTestHost browser) : BrowserLoopbackFixture(browser) {
  [Fact]
  public async Task NavigationDescribesItsOwnPageWhenAnotherTabOpensBeforeItFinishes() {
    var first = await OpenPageAsync();
    var entered = Signal();
    var release = Signal();
    string url = Site.Url("/grow");
    await first.Page.RouteAsync(url, async route => {
      entered.TrySetResult();
      await release.Task.WaitAsync(StepTimeout);
      await route.ContinueAsync();
    });
    Task<ToolOutput> navigation = NavigateAsync("/grow");
    try {
      await entered.Task.WaitAsync(StepTimeout);
      await NavigateAsync("/click", newTab: true);
    } finally {
      release.TrySetResult();
    }
    ToolOutput result = await navigation;
    Assert.Contains($"{url}\nurd:browser/{first.Id}", result.Text, StringComparison.Ordinal);
    Assert.Contains("parked:", result.Text, StringComparison.Ordinal);
    Assert.Equal(Site.Url("/click"), Page.Url);
  }

  [Fact]
  public async Task TabsTreatsEmptyAndOmittedIdsAsListRequests() {
    string url = Site.Url("/click");
    await CallAsync("navigate", ("url", url));

    ToolOutput[] listings = [
      await CallAsync("tabs"),
      await CallAsync("tabs", ("select", ""), ("close", "")),
      await CallAsync("tabs", ("select", " "), ("close", "\t"))
    ];
    string pageId = PageIdFor(listings[0].Text, url);
    foreach (ToolOutput listing in listings) {
      Assert.Contains("Open pages (oldest first):", listing.Text);
      Assert.Equal(pageId, PageIdFor(listing.Text, url));
      Assert.DoesNotContain("Act", listing.Text);
      Assert.DoesNotContain("idle", listing.Text);
    }
  }

  [Fact]
  public async Task TabsSelectReturnsTheSelectedPagesNormalDiffAndUnchangedView() {
    string firstUrl = Site.Url("/grow");
    await CallAsync("navigate", ("url", firstUrl));
    ToolOutput listing = await CallAsync("tabs");
    string firstId = PageIdFor(listing.Text, firstUrl);

    await EvaluateAsync("document.getElementById('out').textContent = 'changed while unselected'");
    string secondUrl = Site.Url("/click");
    ToolOutput secondNavigation = await NavigateAsync("/click", newTab: true);
    ToolOutput secondListing = await CallAsync("tabs");
    string secondId = PageIdFor(secondListing.Text, secondUrl);
    Assert.NotEqual(firstId, secondId);
    Assert.Contains($"urd:browser/{secondId}", secondNavigation.Text);

    ToolOutput snapshot = await CallAsync("snapshot");
    Assert.Contains($"{secondUrl}\nurd:browser/{secondId}", snapshot.Text);

    ToolOutput selected = await CallAsync("tabs", ("select", firstId));
    Assert.Contains("Changed since browser call ", selected.Text);
    Assert.Contains("changed while unselected", selected.Text);
    Assert.Contains("HTTP status: 200", selected.Text);
    Assert.Contains(firstUrl, selected.Text);
    Assert.DoesNotContain("parked:", selected.Text);
    Assert.DoesNotContain("urd:browser/", selected.Text);

    ToolOutput unchanged = await CallAsync("tabs", ("select", firstId));
    Assert.Contains("Page unchanged since browser call ", unchanged.Text);
  }

  [Fact]
  public async Task TabsAcceptsOnePageIdWhenTheOtherIdIsEmpty() {
    string firstUrl = Site.Url("/click");
    string secondUrl = Site.Url("/targets");
    (string firstId, string secondId) = await OpenTwoTabsAsync(firstUrl, secondUrl);

    ToolOutput selected = await CallAsync("tabs", ("select", firstId), ("close", ""));
    Assert.Contains($"Selected page {firstId}.", selected.Text);

    ToolOutput closed = await CallAsync("tabs", ("select", ""), ("close", secondId));
    Assert.Contains($"Closed page {secondId}.", closed.Text);
    Assert.Contains(firstUrl, closed.Text);
    Assert.DoesNotContain(secondUrl, closed.Text);
  }

  [Fact]
  public async Task TabsRejectsTwoPageIdsWithActionableGuidance() {
    ArgumentException error = await Assert.ThrowsAsync<ArgumentException>(() =>
        CallAsync("tabs", ("select", Guid.NewGuid().ToString()), ("close", Guid.NewGuid().ToString())));

    Assert.Equal("For tabs, omit both select and close to list pages, or supply only one with a page ID.", error.Message);
  }

  [Theory]
  [InlineData("select")]
  [InlineData("close")]
  public async Task TabsStillRejectsInvalidNonblankPageIds(string field) {
    ArgumentException error = await Assert.ThrowsAsync<ArgumentException>(() =>
        CallAsync("tabs", (field, "not-a-page-id")));

    Assert.Contains("not-a-page-id", error.Message);
    Assert.Contains("not a page id from the tabs listing", error.Message);
  }

  private async Task<(string First, string Second)> OpenTwoTabsAsync(string firstUrl, string secondUrl) {
    await CallAsync("navigate", ("url", firstUrl));
    await CallAsync("navigate", ("url", secondUrl), ("new_tab", true));
    ToolOutput listing = await CallAsync("tabs");
    return (PageIdFor(listing.Text, firstUrl), PageIdFor(listing.Text, secondUrl));
  }

  private static string PageIdFor(string listing, string url) =>
      listing.Split('\n')
          .Where(line => line.Contains(url, StringComparison.Ordinal))
          .Select(line => Regex.Match(line, @"^[>-] ([0-9a-fA-F-]{36}) "))
          .Where(match => match.Success)
          .Select(match => match.Groups[1].Value)
          .FirstOrDefault() ?? throw new InvalidOperationException($"No page id for {url} in:\n{listing}");
}
