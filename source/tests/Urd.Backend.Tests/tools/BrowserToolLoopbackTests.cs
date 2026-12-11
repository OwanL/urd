using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

[Trait("Category", "BrowserToolLoopback")]
public sealed class BrowserToolLoopbackTests : BrowserLoopbackFixture {
  [Fact]
  public async Task RefClickActsAndReturnsSnapshotAfterTheAction() {
    ToolOutput navigated = await NavigateAsync("/click");
    Assert.Contains("idle", navigated.Text);
    string @ref = RefFor(navigated.Text, "Act");

    ToolOutput clicked = await CallAsync("click", ("ref", @ref));
    Assert.Contains($"Clicked {@ref}.", clicked.Text);
    Assert.Contains("clicked", clicked.Text);
    Assert.DoesNotContain("idle", clicked.Text);

    ToolOutput snapshot = await CallAsync("snapshot");
    Assert.Contains("clicked", snapshot.Text);
  }

  [Fact]
  public async Task ActionResultRepeatsOnlyWhatChangedOnThePage() {
    ToolOutput navigated = await NavigateAsync("/grow");
    Assert.Contains("parked", navigated.Text);

    ToolOutput swapped = await ClickAsync(navigated, "Swap");
    Assert.Contains("swapped", swapped.Text);
    Assert.Contains("Removed:", swapped.Text);
    Assert.Contains(RefFor(navigated.Text, "Temporary"), swapped.Text);
    // The diff must not replay content the last seen snapshot already showed.
    Assert.DoesNotContain("parked", swapped.Text);

    ToolOutput snapshot = await CallAsync("snapshot");
    Assert.Contains("parked", snapshot.Text);
    Assert.Contains("swapped", snapshot.Text);
  }

  [Fact]
  public async Task BaselineSurvivesTurnsOnlyWhileContextStampMatches() {
    CallId = "first";
    await NavigateAsync("/grow");
    ExecutionId = Guid.NewGuid();
    CallId = "second";
    ToolOutput unchanged = await CallAsync("wait", ("ms", 10));
    Assert.Contains("Page unchanged since browser call first.", unchanged.Text);

    CallId = "third";
    await Page.EvaluateAsync("() => document.getElementById('out').textContent = 'changed'");
    ToolOutput changed = await CallAsync("wait", ("ms", 10));
    Assert.Contains("Changed since browser call second:", changed.Text);

    ContextStamp = "compacted";
    ToolOutput reset = await CallAsync("wait", ("ms", 10));
    Assert.Contains("parked", reset.Text);
    Assert.DoesNotContain("since browser call", reset.Text);
    ContextStamp = null;
    await CallAsync("wait", ("ms", 10));
    ToolOutput missing = await CallAsync("wait", ("ms", 10));
    Assert.Contains("parked", missing.Text);
    Assert.DoesNotContain("since browser call", missing.Text);
  }

  [Fact]
  public async Task SiblingAndBackgroundCallsDoNotEstablishBaselines() {
    RequestId = Guid.NewGuid();
    await NavigateAsync("/grow");
    ToolOutput sibling = await CallAsync("wait", ("ms", 10));
    Assert.Contains("parked", sibling.Text);
    RequestId = Guid.NewGuid();
    Background = true;
    ToolOutput background = await CallAsync("wait", ("ms", 10));
    Assert.Contains("parked", background.Text);
    Background = false;
    RequestId = Guid.NewGuid();
    ToolOutput next = await CallAsync("wait", ("ms", 10));
    Assert.Contains("parked", next.Text);
  }

  [Fact]
  public async Task OverlappingCallsFenceBothCaptures() {
    await NavigateAsync("/grow");
    Task<ToolOutput> slow = CallAsync("wait", ("ms", 500));
    await Task.Delay(100);
    ToolOutput overlap = await CallAsync("wait", ("ms", 10));
    ToolOutput finished = await slow;
    Assert.Contains("parked", overlap.Text);
    Assert.Contains("parked", finished.Text);
    ToolOutput after = await CallAsync("wait", ("ms", 10));
    Assert.Contains("parked", after.Text);
    ToolOutput next = await CallAsync("wait", ("ms", 10));
    Assert.Contains("Page unchanged since browser call ", next.Text);
  }

  [Fact]
  public async Task ActionReturnsFullSnapshotWhenChangesAffectMostOfThePage() {
    ToolOutput navigated = await NavigateAsync("/many-change");
    Assert.Contains("Initial row 1", navigated.Text);

    ToolOutput changed = await ClickAsync(navigated, "Change most");
    Assert.Contains("Updated row 6", changed.Text);
    Assert.Contains("Stable row 7", changed.Text);
    Assert.DoesNotContain("Changed since browser call ", changed.Text);
  }

  [Fact]
  public async Task NavigatingToTheSameUrlReturnsTheFullSnapshotForTheNewDocument() {
    ToolOutput first = await NavigateAsync("/reload");
    ToolOutput reloaded = await ClickAsync(first, "Reload");
    Assert.Contains("Venus", reloaded.Text);
    Assert.Contains("Earth", reloaded.Text);
    Assert.Contains("Mars", reloaded.Text);

    ToolOutput marked = await ClickAsync(reloaded, "Mark");
    Assert.Contains("marked", marked.Text);
  }

  [Fact]
  public async Task ReorderNamesTheMovedItemAndItsFreshRefStillTargetsIt() {
    ToolOutput navigated = await NavigateAsync("/reorder");

    ToolOutput moved = await ClickAsync(navigated, "Move");
    Assert.DoesNotContain("astronomy note", moved.Text);

    int venus = moved.Text.IndexOf("Venus", StringComparison.Ordinal);
    int earth = moved.Text.IndexOf("Earth", StringComparison.Ordinal);
    int mercury = moved.Text.IndexOf("Mercury", StringComparison.Ordinal);
    Assert.True(venus >= 0 && earth > venus && mercury > earth,
        $"The reordered snapshot should list Venus, Earth, Mercury:\n{moved.Text}");

    // The moved element is where the reordered snapshot says it is.
    await ClickAsync(moved, "Mercury");
    Assert.Equal("Mercury", await OutTextAsync());
  }

  [Fact]
  public async Task EvaluateReturnsItsValueWithoutSnapshotOrBaselineChange() {
    ToolOutput navigated = await NavigateAsync("/grow");
    Assert.Contains("parked", navigated.Text);

    ToolOutput evaluated = await EvaluateAsync("console.error('boom'); document.getElementById('out').textContent = 'evaled'; 'done'");
    Assert.Contains("Evaluated: \"done\"", evaluated.Text);
    // The value, and any notices, come back without a page view: no URL line, no diff fragment
    // marker, and none of the content the last inline snapshot already showed.
    Assert.Contains("Console error", evaluated.Text);
    Assert.Contains("boom", evaluated.Text);
    Assert.DoesNotContain(Site.Url("/grow"), evaluated.Text);
    Assert.DoesNotContain("Changed since browser call ", evaluated.Text);
    Assert.DoesNotContain("parked", evaluated.Text);

    // No snapshot was taken, so the change evaluate made is still unseen, and the next
    // action's diff against the untouched baseline must report it.
    ToolOutput waited = await CallAsync("wait", ("ms", 10));
    Assert.Contains("Waited 10 ms.", waited.Text);
    Assert.Contains("Changed since browser call ", waited.Text);
    Assert.Contains("evaled", waited.Text);
  }

  [Fact]
  public async Task ScopedSnapshotRefsAreClickableAndDoNotReplaceThePageBaseline() {
    Site.Add("/scoped", """
      <!doctype html><html><body>
      <p>Outside context: this stays visible on the page, but should not be part of the scoped view.</p>
      <p>More surrounding context to make a diff worthwhile after the button is clicked.</p>
      <section aria-label="Controls">
        <button onclick="document.getElementById('out').textContent = 'applied'">Apply</button>
        <output id="out">pending</output>
      </section>
      </body></html>
      """);
    ToolOutput navigated = await NavigateAsync("/scoped");
    ToolOutput scoped = await CallAsync("snapshot", ("ref", RefFor(navigated.Text, "Controls")));
    Assert.Contains("pending", scoped.Text);
    Assert.DoesNotContain("Outside context", scoped.Text);

    ToolOutput clicked = await ClickAsync(scoped, "Apply");
    Assert.Contains("Changed since browser call ", clicked.Text);
    Assert.Contains("applied", clicked.Text);
    Assert.DoesNotContain("Outside context", clicked.Text);
  }

  // Background results can be delivered out of capture order, so their captures must never
  // become the baseline: the next foreground action then has no baseline to diff against and
  // shows its own complete capture, not a diff against the unordered background view.
  [Fact]
  public async Task BackgroundSnapshotDoesNotBecomeThePageBaseline() {
    Site.Add("/stable", """
      <!doctype html><html><body>
      <p>stationary boardwalk signage</p>
      <button onclick="document.getElementById('out').textContent = 'clicked'">Act</button>
      <output id="out">idle</output>
      </body></html>
      """);
    await NavigateAsync("/stable");
    await EvaluateAsync("document.getElementById('out').textContent = 'prepped'");

    Background = true;
    ToolOutput background = await CallAsync("snapshot");
    Background = false;
    Assert.Contains("prepped", background.Text);

    ToolOutput clicked = await ClickAsync(background, "Act");
    Assert.Contains("clicked", clicked.Text);
    Assert.DoesNotContain("Changed since browser call ", clicked.Text);
    Assert.Contains("stationary boardwalk signage", clicked.Text);
  }

  [Fact]
  public async Task ActingOnAStaleRefFailsAndPointsToTheSnapshotAction() {
    ToolOutput navigated = await NavigateAsync("/stale");
    string target = RefFor(navigated.Text, "Target");

    await NavigateAsync("/elsewhere");
    // The old document's ref must not resolve against the new document, even where the new
    // snapshot reuses the same ref number for a different element.
    InvalidOperationException stale = await Assert.ThrowsAsync<InvalidOperationException>(
        () => CallAsync("click", ("ref", target)));
    Assert.Contains("snapshot", stale.Message);
    Assert.Equal("quiet", await OutTextAsync());
  }
}
