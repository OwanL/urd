using System.Text.RegularExpressions;
using Urd.Core.Tools;
using Xunit;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Tools;

[Trait("Category", "BrowserToolLoopback")]
[Collection(nameof(BrowserTestDriver.Pages))]
public sealed class BrowserToolTabsLoopbackTests(BrowserTestDriver driver) : BrowserLoopbackFixture(driver) {
  [Fact]
  public async Task TabsListSelectAndClosePreserveTheSelectedPagesDiff() {
    string firstUrl = Site.Url("/grow");
    await NavigateAsync("/grow");
    ToolOutput listing = await CallAsync("tabs");
    Assert.Contains("Open pages (oldest first):", listing.Text);
    Assert.DoesNotContain("parked:", listing.Text);
    string firstId = PageIdFor(listing.Text, firstUrl);
    ToolOutput blank = await CallAsync("tabs", ("select", " "), ("close", "\t"));
    Assert.Equal(listing.Text, blank.Text);

    await EvaluateAsync("document.getElementById('out').textContent = 'changed while unselected'");
    string secondUrl = Site.Url("/click");
    ToolOutput secondNavigation = await NavigateAsync("/click", newTab: true);
    ToolOutput secondListing = await CallAsync("tabs");
    string secondId = PageIdFor(secondListing.Text, secondUrl);
    Assert.NotEqual(firstId, secondId);
    Assert.Contains($"urd:browser/{secondId}", secondNavigation.Text);

    ToolOutput snapshot = await CallAsync("snapshot");
    Assert.Contains($"{secondUrl}\nurd:browser/{secondId}", snapshot.Text);

    ToolOutput selected = await CallAsync("tabs", ("select", firstId), ("close", ""));
    Assert.Contains($"Selected page {firstId}.", selected.Text);
    Assert.Contains("Changed since browser call ", selected.Text);
    Assert.Contains("changed while unselected", selected.Text);
    Assert.Contains("HTTP status: 200", selected.Text);
    Assert.Contains(firstUrl, selected.Text);
    Assert.DoesNotContain("parked:", selected.Text);
    Assert.DoesNotContain("urd:browser/", selected.Text);

    ToolOutput unchanged = await CallAsync("tabs", ("select", firstId));
    Assert.Contains("Page unchanged since browser call ", unchanged.Text);

    ToolOutput closed = await CallAsync("tabs", ("select", ""), ("close", secondId));
    Assert.Contains($"Closed page {secondId}.", closed.Text);
    Assert.Contains(firstUrl, closed.Text);
    Assert.DoesNotContain(secondUrl, closed.Text);
  }

  private static string PageIdFor(string listing, string url) =>
      listing.Split('\n')
          .Where(line => line.Contains(url, StringComparison.Ordinal))
          .Select(line => Regex.Match(line, @"^[>-] ([0-9a-fA-F-]{36}) "))
          .Where(match => match.Success)
          .Select(match => match.Groups[1].Value)
          .FirstOrDefault() ?? throw new InvalidOperationException($"No page id for {url} in:\n{listing}");
}
