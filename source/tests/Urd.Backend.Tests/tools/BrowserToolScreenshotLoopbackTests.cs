using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

[Trait("Category", "BrowserToolLoopback")]
public sealed class BrowserToolScreenshotLoopbackTests : BrowserLoopbackFixture {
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

  [Fact]
  public async Task ClickAtNeverRedirectsAcrossConcurrentResizes() {
    await NavigateAsync("/targets");
    BrowserInteraction interaction = Interaction;
    string previous = "";
    int landed = 0;
    int stale = 0;
    for (int round = 0; round < 30; round++) {
      await interaction.ResizeAsync(1200, 900);
      await CallAsync("screenshot");
      // Immediate resizes make the click_at lose the epoch race most rounds; delayed resizes
      // let it win the gate, which is exactly when a non-atomic check could redirect the click.
      using CancellationTokenSource resizing = new();
      Task resizer = ResizeLoopAsync(interaction, TimeSpan.FromMilliseconds(round % 2 is 0 ? 0 : 30),
          resizing.Token);
      InvalidOperationException? rejected = null;
      try {
        await CallAsync("click_at", ("x", 1100), ("y", 850));
        landed++;
      } catch (InvalidOperationException error) when (error.Message.Contains("viewport changed")) {
        rejected = error;
        stale++;
      } finally {
        await resizing.CancelAsync();
        await resizer;
      }
      string current = await OutTextAsync();
      if (rejected is null)
        Assert.Equal(previous + "B", current);
      else
        Assert.Equal(previous, current);
      previous = current;
    }
    Assert.Equal(30, landed + stale);
    Assert.True(landed >= 10, $"Only {landed} of 30 click_at calls landed; the atomic path was barely exercised.");
  }

  private static async Task ResizeLoopAsync(BrowserInteraction interaction, TimeSpan startDelay,
      CancellationToken cancellation) {
    try {
      if (startDelay > TimeSpan.Zero)
        await Task.Delay(startDelay, cancellation).ConfigureAwait(false);
      while (!cancellation.IsCancellationRequested) {
        await interaction.ResizeAsync(700, 500).ConfigureAwait(false);
        await interaction.ResizeAsync(1200, 900).ConfigureAwait(false);
        await Task.Delay(1, cancellation).ConfigureAwait(false);
      }
    } catch (OperationCanceledException) {
      // The round is over.
    }
  }
}
