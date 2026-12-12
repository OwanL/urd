using System.Text.Json.Nodes;
using Microsoft.Playwright;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

[Trait("Category", "BrowserToolLoopback")]
[Collection(nameof(BrowserTestDriver.Navigation))]
public sealed class BrowserToolCancellationLoopbackTests(BrowserTestHost browser) : BrowserLoopbackFixture(browser) {
  [Fact]
  public async Task CancellationDoesNotCompleteWhileADispatchedClickCanStillAct() {
    Site.Add("/disabled", """
      <button disabled onclick="document.getElementById('out').textContent = 'clicked'">Act</button>
      <div id="out">idle</div>
      """);
    ToolOutput before = await NavigateAsync("/disabled");
    using CancellationTokenSource cancellation = new();
    Task<ToolOutput> click = CallAsync("click", cancellation.Token, ("ref", RefFor(before.Text, "Act")));
    await Task.Delay(300);
    await cancellation.CancelAsync();
    try {
      await Assert.ThrowsAsync<TimeoutException>(() => click.WaitAsync(TimeSpan.FromMilliseconds(500)));
    } finally {
      await Page.GetByRole(AriaRole.Button, new() { Name = "Act" })
          .EvaluateAsync("button => button.disabled = false");
    }
    OperationCanceledException error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => click);
    Assert.Equal(cancellation.Token, error.CancellationToken);
    Assert.Equal("clicked", await Page.Locator("#out").TextContentAsync());
  }

  [Fact]
  public async Task CancellationWaitsForADispatchedNavigation() {
    TaskCompletionSource requested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Site.Add("/held-navigation", "<h1>Arrived</h1>", () => {
      requested.TrySetResult();
      return release.Task.WaitAsync(StepTimeout);
    });
    await NavigateAsync("/click");
    using CancellationTokenSource cancellation = new();
    Task<ToolOutput> navigation = CallAsync("navigate", cancellation.Token,
        ("url", Site.Url("/held-navigation")));
    try {
      await requested.Task.WaitAsync(StepTimeout);
      await cancellation.CancelAsync();
      await Assert.ThrowsAsync<TimeoutException>(() => navigation.WaitAsync(TimeSpan.FromMilliseconds(500)));
    } finally {
      release.TrySetResult();
    }
    OperationCanceledException error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => navigation);
    Assert.Equal(cancellation.Token, error.CancellationToken);
    Assert.Equal(Site.Url("/held-navigation"), Page.Url);
  }

  [Fact]
  public async Task CancellationWaitsForAnEvaluationAlreadyRunningInThePage() {
    await NavigateAsync("/click");
    using CancellationTokenSource cancellation = new();
    Task<ToolOutput> evaluate = CallAsync("evaluate", cancellation.Token,
        ("expression", "new Promise(resolve => { window.releaseEvaluation = resolve; })"));
    IPage page = Page;
    await page.WaitForFunctionAsync("() => typeof window.releaseEvaluation === 'function'");
    await cancellation.CancelAsync();
    try {
      await Assert.ThrowsAsync<TimeoutException>(() => evaluate.WaitAsync(TimeSpan.FromMilliseconds(500)));
    } finally {
      await page.EvaluateAsync("() => window.releaseEvaluation('done')");
    }
    OperationCanceledException error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => evaluate);
    Assert.Equal(cancellation.Token, error.CancellationToken);
  }

  [Fact]
  public async Task CancelledFillDoesNotStartLaterFields() {
    Site.Add("/form", """
      <input aria-label="First" disabled><input aria-label="Second">
      """);
    ToolOutput before = await NavigateAsync("/form");
    JsonArray fields = [
      new JsonObject { ["ref"] = RefFor(before.Text, "First"), ["value"] = "one" },
      new JsonObject { ["ref"] = RefFor(before.Text, "Second"), ["value"] = "two" }
    ];
    using CancellationTokenSource cancellation = new();
    Task<ToolOutput> fill = CallAsync("fill_form", cancellation.Token, ("form", fields));
    await Task.Delay(300);
    await cancellation.CancelAsync();
    await Page.GetByRole(AriaRole.Textbox, new() { Name = "First" })
        .EvaluateAsync("input => input.disabled = false");
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fill);
    Assert.Equal("", await Page.GetByRole(AriaRole.Textbox, new() { Name = "Second" }).InputValueAsync());
  }

  [Fact]
  public async Task ActionNavigationWaitCanBeCancelledBeforeCommit() {
    Site.Add("/depart", "<a href='/held'>Depart</a>");
    TaskCompletionSource requested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Site.Add("/held", "<p>Arrived after cancellation</p>", () => {
      requested.SetResult();
      return release.Task.WaitAsync(StepTimeout);
    });
    ToolOutput before = await NavigateAsync("/depart");
    using CancellationTokenSource cancellation = new();
    Task<ToolOutput> click = CallAsync("click", cancellation.Token, ("ref", RefFor(before.Text, "Depart")));
    try {
      await requested.Task.WaitAsync(StepTimeout);
      await cancellation.CancelAsync();
      await Assert.ThrowsAnyAsync<OperationCanceledException>(() => click.WaitAsync(TimeSpan.FromSeconds(5)));
    } finally {
      release.SetResult();
    }

    await WaitForSnapshotTextAsync("Arrived after cancellation");
  }
}
