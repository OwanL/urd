using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

[Trait("Category", "BrowserToolLoopback")]
[Collection(nameof(BrowserTestDriver.Navigation))]
public sealed class BrowserToolScreenshotLoopbackTests(BrowserTestDriver driver) : BrowserLoopbackFixture(driver) {
  [Fact]
  public async Task ClickAtUsesTheLatestScreenshotAndRejectsStaleAndOutsideCoordinates() {
    await NavigateAsync("/targets");
    BrowserInteraction interaction = Interaction;

    InvalidOperationException noBasis = await Assert.ThrowsAsync<InvalidOperationException>(
        () => CallAsync("click_at", ("x", 100), ("y", 50)));
    Assert.Contains("Take a screenshot first", noBasis.Message);

    ToolOutput shot = await CallAsync("screenshot");
    Assert.Contains("Captured 1280x800.", shot.Text);
    ToolOutput clicked = await CallAsync("click_at", ("x", 100), ("y", 50));
    Assert.Contains("Clicked at 100,50.", clicked.Text);
    Assert.Equal("A", await OutTextAsync());

    await interaction.ResizeAsync(900, 600);
    InvalidOperationException stale = await Assert.ThrowsAsync<InvalidOperationException>(
        () => CallAsync("click_at", ("x", 100), ("y", 50)));
    Assert.Contains("The viewport changed since the screenshot", stale.Message);
    Assert.Equal("A", await OutTextAsync());

    ToolOutput fresh = await CallAsync("screenshot");
    Assert.Contains("Captured 900x600.", fresh.Text);
    await CallAsync("click_at", ("x", 100), ("y", 50));
    Assert.Equal("AA", await OutTextAsync());
    ArgumentException outside = await Assert.ThrowsAsync<ArgumentException>(
        () => CallAsync("click_at", ("x", 900), ("y", 50)));
    Assert.Contains("inside the 900x600 screenshot", outside.Message);
  }
}
