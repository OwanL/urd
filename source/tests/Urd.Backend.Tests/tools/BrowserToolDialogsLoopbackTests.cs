using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

[Trait("Category", "BrowserToolLoopback")]
[Collection(nameof(BrowserTestDriver.Navigation))]
public sealed class BrowserToolDialogsLoopbackTests(BrowserTestDriver driver) : BrowserLoopbackFixture(driver) {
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
  public async Task DialogExplainsHowToRespondAndThatLaterClicksAreNotQueued() {
    ToolOutput navigated = await NavigateAsync("/dialog");
    string @ref = RefFor(navigated.Text, "Warn");

    ToolOutput clicked = await CallAsync("click", ("ref", @ref));
    Assert.Contains("A dialog blocks this page: alert \"blocked\"", clicked.Text);
    Assert.Contains("The viewer cannot show or answer it. Use action=dialog", clicked.Text);

    ToolOutput refused = await CallAsync("click", ("ref", @ref));
    Assert.DoesNotContain("Clicked", refused.Text);
    Assert.Contains("A dialog blocks this page", refused.Text);
    Assert.Contains("not queued", refused.Text);
    Assert.Contains("Retry rejected actions", refused.Text);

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
    ToolOutput returned = await WaitForSnapshotTextAsync("idle");
    Assert.Contains("idle", returned.Text);
    Assert.Equal(Site.Url("/click"), Page.Url);
  }
}
