using Microsoft.Playwright;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

[Trait("Category", "BrowserToolLoopback")]
[Collection(nameof(BrowserTestDriver.Navigation))]
public sealed class BrowserToolSnapshotOutputLoopbackTests(BrowserTestDriver driver) : BrowserLoopbackFixture(driver) {
  [Fact]
  public async Task OversizedSnapshotSpillsOnceAndStillBecomesTheDiffBaseline() {
    const string dummy = "dummy-password-in-frame";
    ToolOutput navigated = await NavigateAsync("/flood");
    IPage page = Page;
    await page.EvaluateAsync("""
      () => {
        const frame = document.createElement('iframe');
        frame.srcdoc = '<input type="password" aria-label="Frame password">' +
                       '<input type="password" aria-label="Recovery password">';
        document.body.prepend(frame);
      }
      """);
    await page.FrameLocator("iframe").GetByLabel("Frame password").FillAsync(dummy);
    ToolOutput flooded = await ClickAsync(navigated, "Flood");
    string spill = Assert.Single(SpillPaths(flooded.Text));
    Assert.True(ToolOutputLimit.Fits(flooded.Text));
    Assert.DoesNotContain("Page view truncated", flooded.Text);
    Assert.DoesNotContain("item-0100", flooded.Text);
    string full = await File.ReadAllTextAsync(spill);
    Assert.False(ToolOutputLimit.Fits(full));
    Assert.Contains("item-0001", full);
    Assert.Contains("item-0100", full);
    Assert.Contains("<redacted credentials>", full);
    Assert.DoesNotContain(dummy, full);

    const string recovery = "dummy-recovery-password";
    await page.FrameLocator("iframe").GetByLabel("Recovery password").FillAsync(recovery);
    ToolOutput marked = await ClickAsync(flooded, "Mark");
    Assert.Empty(SpillPaths(marked.Text));
    Assert.Contains("Changed since browser call ", marked.Text);
    Assert.Contains("mark applied", marked.Text);
    Assert.Contains("<redacted credentials>", marked.Text);
    Assert.DoesNotContain(recovery, marked.Text);
    Assert.DoesNotContain("item-0001", marked.Text);
  }

  [Fact]
  public async Task WideSnapshotSpillsCompleteViewWithAnActionableLateRef() {
    Site.Add("/wide", """
      <!doctype html><html><body><main id="rows"></main><output id="out">waiting</output>
      <script>
        // Keep a meaningful late ref with fewer nodes; the longer labels still exceed the byte cap.
        for (let i = 0; i < 120; i++) {
          const button = document.createElement('button');
          button.textContent = `wide-${String(i).padStart(4, '0')}: ${'lantern ridge '.repeat(36)}`;
          button.onclick = () => document.getElementById('out').textContent = `selected-${i}`;
          document.getElementById('rows').append(button);
        }
      </script></body></html>
      """);

    ToolOutput view = await NavigateAsync("/wide");
    string full = await File.ReadAllTextAsync(Assert.Single(SpillPaths(view.Text)));
    Assert.False(ToolOutputLimit.Fits(full));
    Assert.True(ToolOutputLimit.Fits(view.Text));
    Assert.Contains("wide-0000", full);
    Assert.Contains("wide-0119", full);

    ToolOutput clicked = await CallAsync("click", ("ref", RefFor(full, "wide-0119")));
    Assert.Contains("selected-119", clicked.Text);
  }

  // A scoped snapshot of a subtree that overflows the shared cap must spill the complete capture
  // once and keep one uniform depth of kept refs in the view, like an oversized full view, not a
  // blind prefix cut that drops the tail of the subtree
  [Fact]
  public async Task OversizedScopedSnapshotSpillsCompleteSubtreeWithAFittingDepthView() {
    Site.Add("/forest", """
      <!doctype html><html><body>
      <p>Grove index signage: this header stays outside the groups below.</p>
      <output id="out">quiet</output>
      <section aria-label="Forest" id="forest"></section>
      <script>
        let html = '';
        // Use longer subtree text to force a byte spill without constructing hundreds more groups.
        for (let i = 0; i < 100; i++)
          html += `<div role="group" aria-label="grove-${String(i).padStart(3, '0')}"
              onclick="document.getElementById('out').textContent += ' picked'"
              ><p>grove detail: ${'mossy ridge '.repeat(44)}</p></div>`;
        document.getElementById('forest').innerHTML = html;
      </script></body></html>
      """);
    ToolOutput view = await NavigateAsync("/forest");
    string wholePage = await File.ReadAllTextAsync(Assert.Single(SpillPaths(view.Text)));
    Assert.True(ToolOutputLimit.Fits(view.Text));

    ToolOutput scoped = await CallAsync("snapshot", ("ref", RefFor(wholePage, "Forest")));
    string spill = Assert.Single(SpillPaths(scoped.Text));
    Assert.Contains("urd-browser-snapshot-", spill);
    Assert.True(ToolOutputLimit.Fits(scoped.Text));
    string subtree = await File.ReadAllTextAsync(spill);
    Assert.False(ToolOutputLimit.Fits(subtree));
    Assert.Contains("grove-000", subtree);
    Assert.Contains("grove-099", subtree);
    Assert.Contains("mossy ridge", subtree);
    Assert.Contains("grove-000", scoped.Text);
    Assert.Contains("grove-099", scoped.Text);
    Assert.DoesNotContain("mossy ridge", scoped.Text);

    ToolOutput picked = await ClickAsync(scoped, "grove-099")
        .WaitAsync(StepTimeout);
    Assert.Contains("picked", picked.Text);
  }
}
