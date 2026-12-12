using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

[Trait("Category", "BrowserToolLoopback")]
public sealed class BrowserToolTabsLoopbackTests : BrowserLoopbackFixture {
  [Fact]
  public async Task TabsTreatsEmptyAndOmittedIdsAsListRequests() {
    string url = Site.Url("/click");
    await CallAsync("navigate", ("url", url));

    ToolOutput omitted = await CallAsync("tabs");
    string pageId = PageIdFor(omitted.Text, url);
    Assert.Contains("Open pages (oldest first):", omitted.Text);
    Assert.DoesNotContain("Act", omitted.Text);
    Assert.DoesNotContain("idle", omitted.Text);

    ToolOutput empty = await CallAsync("tabs", ("select", ""), ("close", ""));
    Assert.Contains("Open pages (oldest first):", empty.Text);
    Assert.Contains(pageId, empty.Text);
    Assert.DoesNotContain("Act", empty.Text);
    Assert.DoesNotContain("idle", empty.Text);

    ToolOutput whitespace = await CallAsync("tabs", ("select", " "), ("close", "\t"));
    Assert.Contains("Open pages (oldest first):", whitespace.Text);
    Assert.Contains(pageId, whitespace.Text);
    Assert.DoesNotContain("Act", whitespace.Text);
    Assert.DoesNotContain("idle", whitespace.Text);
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
    Assert.DoesNotContain("parked:", selected.Text);
    Assert.DoesNotContain("urd:browser/", selected.Text);

    ToolOutput unchanged = await CallAsync("tabs", ("select", firstId));
    Assert.Contains("Page unchanged since browser call ", unchanged.Text);
  }

  [Fact]
  public async Task TabsListDoesNotSetTheBaselineForASelectedPagesFirstView() {
    Site.Add("/unseen", "<main>first view without a baseline</main>");
    BrowserPage<IPage> page = await OpenPageAsync();
    await page.Page.GotoAsync(Site.Url("/unseen"));

    ToolOutput listing = await CallAsync("tabs");
    Assert.Contains(page.Id.ToString(), listing.Text);
    Assert.DoesNotContain("first view without a baseline", listing.Text);

    ToolOutput selected = await CallAsync("tabs", ("select", page.Id.ToString()));
    Assert.Contains("first view without a baseline", selected.Text);
    Assert.DoesNotContain("Changed since browser call ", selected.Text);
    Assert.DoesNotContain("Page unchanged since browser call ", selected.Text);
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
    (string firstId, string secondId) = await OpenTwoTabsAsync(Site.Url("/click"), Site.Url("/targets"));

    ArgumentException error = await Assert.ThrowsAsync<ArgumentException>(() =>
        CallAsync("tabs", ("select", firstId), ("close", secondId)));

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
