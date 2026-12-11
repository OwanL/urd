using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

[Trait("Category", "BrowserToolLoopback")]
public sealed class BrowserToolDialogsLoopbackTests : BrowserLoopbackFixture {
  [Fact]
  public async Task DialogInActionNavigationIsReportedBeforeTheNewDocumentLoads() {
    Site.Add("/depart", "<a href='/alert-load'>Depart</a>");
    ToolOutput before = await NavigateAsync("/depart");

    ToolOutput result = await ClickAsync(before, "Depart")
        .WaitAsync(TimeSpan.FromSeconds(5));
    Assert.Contains("A dialog blocks this page: alert \"on load\"", result.Text);

    await CallAsync("dialog", ("dismiss", true));
    await WaitForSnapshotTextAsync("arrived");
  }

  [Fact]
  public async Task ClickTriggeredDialogIsReportedInsteadOfBlockingFurtherActions() {
    ToolOutput navigated = await NavigateAsync("/dialog");
    string @ref = RefFor(navigated.Text, "Warn");

    ToolOutput clicked = await CallAsync("click", ("ref", @ref));
    Assert.Contains("A dialog blocks this page: alert \"blocked\"", clicked.Text);

    ToolOutput refused = await CallAsync("click", ("ref", @ref));
    Assert.DoesNotContain("Clicked", refused.Text);
    Assert.Contains("A dialog blocks this page", refused.Text);

    ToolOutput answered = await CallAsync("dialog", ("dismiss", true));
    Assert.Contains("Dialog dismissed.", answered.Text);
    ToolOutput freed = await EvaluateAsync("2 + 3");
    Assert.Contains("Evaluated: 5", freed.Text);
  }

  [Fact]
  public async Task PromptDialogShowsItsDefaultAndAcceptAnswersWithThePromptText() {
    ToolOutput navigated = await NavigateAsync("/prompt");
    string @ref = RefFor(navigated.Text, "Ask");

    ToolOutput clicked = await CallAsync("click", ("ref", @ref));
    Assert.Contains("A dialog blocks this page: prompt \"Name?\" (default \"dflt\")", clicked.Text);

    ToolOutput answered = await CallAsync("dialog", ("accept", true), ("prompt", "Ada"));
    Assert.Contains("Dialog accepted.", answered.Text);
    Assert.Contains("Ada", answered.Text);
  }

  [Fact]
  public async Task NavigateReportsAnOpenPageDialogInsteadOfHanging() {
    // The dialog opens while the load the goto is waiting for is still blocked by it.
    ToolOutput navigated = await NavigateAsync("/alert-load");
    Assert.Contains("A dialog blocks this page: alert \"on load\"", navigated.Text);
    Assert.DoesNotContain("arrived", navigated.Text);

    ToolOutput answered = await CallAsync("dialog", ("dismiss", true));
    Assert.Contains("Dialog dismissed.", answered.Text);
    ToolOutput snapshot = await CallAsync("snapshot");
    Assert.Contains("arrived", snapshot.Text);
  }

  [Fact]
  public async Task NavigationBackReportsABeforeunloadDialogInsteadOfHanging() {
    await NavigateAsync("/click");
    await NavigateAsync("/leaver");
    // Real activation, without which beforeunload dialogs are not offered.
    await CallAsync("click", ("ref", RefFor((await CallAsync("snapshot")).Text, "Stay")));

    ToolOutput backed = await CallAsync("back");
    // Headless Chromium reports the dialog without its beforeunload message.
    Assert.Contains("A dialog blocks this page: beforeunload", backed.Text);

    ToolOutput answered = await CallAsync("dialog", ("accept", true));
    Assert.Contains("Dialog accepted.", answered.Text);
    (await WaitForSnapshotTextAsync("idle")).Text.Contains("idle");
  }
}
