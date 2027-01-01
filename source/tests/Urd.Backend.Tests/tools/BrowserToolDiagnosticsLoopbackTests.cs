using Microsoft.Playwright;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

[Trait("Category", "BrowserToolLoopback")]
[Collection(nameof(BrowserTestDriver.Pages))]
public sealed class BrowserToolDiagnosticsLoopbackTests(BrowserTestDriver driver) : BrowserLoopbackFixture(driver) {
  [Fact]
  public async Task SharedBrowserRequestsHardwareAccelerationWithoutDisablingTheSandbox() {
    await NavigateAsync("/click");
    ICDPSession session = await Page.Context.Browser!.NewBrowserCDPSessionAsync();
    try {
      var info = await session.SendAsync("SystemInfo.getInfo");
      string[] switches = info!.Value.GetProperty("commandLine").GetString()!.Split(' ');
      Assert.Contains("--enable-gpu", switches);
      bool displayless = OperatingSystem.IsLinux() && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))
          && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
      Assert.Equal(displayless, switches.Contains("--use-angle=vulkan"));
      Assert.DoesNotContain("--no-sandbox", switches);
      Assert.DoesNotContain("--disable-gpu-sandbox", switches);
    } finally {
      await session.DetachAsync();
    }
  }

  [Fact]
  public async Task StatusFollowsTheCommittedDocumentAcrossRedirectHistoryAndReload() {
    ToolOutput start = await NavigateAsync("/click");
    Assert.Contains("HTTP status: 200", start.Text);
    await Page.RouteAsync(Site.Url("/redirect"), route => route.FulfillAsync(new() {
      Status = 302, Headers = new Dictionary<string, string> { ["Location"] = Site.Url("/destination") }
    }));
    // Navigate waits for commitment. A click can return while the old document is still current.
    ToolOutput arrival = await NavigateAsync("/redirect");
    Assert.Contains(Site.Url("/destination"), arrival.Text);
    Assert.False(arrival.IsError);
    Assert.Contains("HTTP status: 404", arrival.Text);
    ToolOutput unchanged = await CallAsync("wait", ("ms", 10));
    Assert.Contains("Page unchanged since browser call", unchanged.Text);
    Assert.Contains(Site.Url("/destination"), unchanged.Text);
    Assert.Contains("HTTP status: 404", unchanged.Text);
    await EvaluateAsync("history.pushState(null, '', '/new-path')");
    Assert.Contains("HTTP status: 404", (await CallAsync("snapshot")).Text);

    Site.Add("/new-path", "<h1>Loaded</h1><iframe src='/missing'></iframe>");
    await Page.ReloadAsync();
    ToolOutput reload = await CallAsync("snapshot");
    Assert.Contains("HTTP status: 200", reload.Text);
    Assert.DoesNotContain("HTTP status: 404", reload.Text);
    Assert.DoesNotContain("Resource (", reload.Text);
  }

  [Fact]
  public async Task AbortedImageIsNotAMainNavigationFailure() {
    await NavigateAsync("/click");
    string image = Site.Url("/image");
    await Page.RouteAsync(image, route => route.AbortAsync("aborted"));
    await Page.EvaluateAsync("() => new Promise(resolve => { const i = new Image(); i.onerror = () => resolve(); i.src = '/image'; })");
    ToolOutput result = await CallAsync("wait", ("ms", 10));
    Assert.Contains("Page unchanged since browser call", result.Text);
    Assert.Contains(Site.Url("/click"), result.Text);
    Assert.Contains("HTTP status: 200", result.Text);
    Assert.False(result.IsError);
    Assert.Contains($"Resource (image) aborted: GET {image} - net::ERR_ABORTED", result.Text);
    Assert.DoesNotContain("Main navigation request", result.Text);
  }

  [Fact]
  public async Task ConsoleErrorsAndFailedRequestsAreReportedOncePerDocument() {
    string url = Site.Url("/click");
    await CallAsync("navigate", ("url", url));
    const string expression = "async () => { console.error('noise'); await fetch('http://127.0.0.1:1/noise').catch(() => {}); return 'done'; }";

    ToolOutput first = await EvaluateAsync(expression);
    Assert.Contains("Console error: noise", first.Text);
    Assert.Contains("Resource (fetch) failed: GET http://127.0.0.1:1/noise", first.Text);
    // Chromium may report its own network error later than the failed fetch.
    // Check the duplicate diagnostics this expression actually emitted.
    ToolOutput repeated = await EvaluateAsync(expression);
    Assert.DoesNotContain("Console error: noise", repeated.Text);
    Assert.DoesNotContain("Resource (", repeated.Text);
    await EvaluateAsync("location.hash = 'section'");
    ToolOutput sameDocument = await EvaluateAsync(expression);
    Assert.DoesNotContain("Console error: noise", sameDocument.Text);
    Assert.DoesNotContain("Resource (", sameDocument.Text);
    ToolOutput fresh = await EvaluateAsync("console.error('new noise')");
    Assert.Contains("Console error: new noise", fresh.Text);
    Assert.DoesNotContain("Console error: noise", fresh.Text);

    await CallAsync("navigate", ("url", url));
    ToolOutput reloaded = await EvaluateAsync(expression);
    Assert.Contains("Console error: noise", reloaded.Text);
    Assert.Contains("Resource (fetch) failed: GET http://127.0.0.1:1/noise", reloaded.Text);
  }

  [Fact]
  public async Task PendingNavigationDoesNotResetDiagnosticsUntilTheNewDocumentCommits() {
    await NavigateAsync("/click");
    IPage page = Page;
    string failure = Site.Url("/failed-diagnostic");
    string emit = $$"""
      async () => { console.error('pending noise'); await fetch('{{failure}}').catch(() => {}); }
      """;
    await page.RouteAsync(failure, route => route.AbortAsync());
    ToolOutput seeded = await EvaluateAsync(emit);
    Assert.Contains("Console error: pending noise", seeded.Text);
    Assert.Contains("Resource (fetch) failed: GET " + failure, seeded.Text);

    // The old document waits on a fetch that is answered only after the next navigation
    // request arrives. A separate listener holds the navigation response until we check dedup.
    await using BrowserLoopbackSite nextSite = new();
    await nextSite.StartAsync();
    TaskCompletionSource requested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Site.Add("/trigger-history", "trigger", () => requested.Task.WaitAsync(StepTimeout));
    string destination = nextSite.Url("/next-document");
    nextSite.Add("/next-document", $"<script>window.diagnostics = ({emit})()</script>", () => {
      requested.SetResult();
      return release.Task.WaitAsync(StepTimeout);
    });
    TaskCompletionSource historyChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    page.FrameNavigated += (_, frame) => {
      if (frame == page.MainFrame && frame.Url == Site.Url("/click#old-document"))
        historyChanged.TrySetResult();
    };
    TaskCompletionSource requestFailed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    page.RequestFailed += (_, request) => {
      if (request.Url == failure)
        requestFailed.TrySetResult();
    };
    await page.EvaluateAsync($$"""
      () => {
        fetch('/trigger-history').then(() => {
          history.pushState(null, '', '#old-document');
          return ({{emit}})();
        });
      }
      """);
    Task<IResponse?> navigation = page.GotoAsync(destination);
    (string[] Errors, string[] FailedRequests) repeated;
    try {
      await historyChanged.Task.WaitAsync(StepTimeout);
      await requestFailed.Task.WaitAsync(StepTimeout);
      repeated = Interaction.DrainEvents();
    } finally {
      release.SetResult();
    }
    await navigation.WaitAsync(StepTimeout);
    ToolOutput committed = await EvaluateAsync("window.diagnostics");
    Assert.DoesNotContain(repeated.Errors, error => error.StartsWith("pending noise", StringComparison.Ordinal));
    Assert.DoesNotContain(repeated.FailedRequests, request => request.StartsWith("Resource (fetch) failed: GET " + failure, StringComparison.Ordinal));
    Assert.Contains("Console error: pending noise", committed.Text);
    Assert.Contains("Resource (fetch) failed: GET " + failure, committed.Text);
  }

  // The ref matches nothing, so the scoped snapshot fails fast; the diagnostics it drained must
  // come back for the next action instead of disappearing with the failed result.
  [Fact]
  public async Task FailedScopedSnapshotKeepsItsDrainedDiagnosticsForTheNextAction() {
    await NavigateAsync("/click");
    // Recorded directly on the page, so no tool result has reported or drained them yet.
    await Page
        .EvaluateAsync("() => { console.error('sticky'); fetch('http://127.0.0.1:1/sticky').catch(() => {}); }");

    InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
        CallAsync("snapshot", ("ref", "e999")));
    Assert.Contains("ref may not be found or may be stale", error.Message);
    Assert.Contains("snapshot without a ref", error.Message);
    Assert.DoesNotContain("effects may have occurred", error.Message);

    ToolOutput later = await EvaluateAsync("'kept'");
    Assert.Contains("Evaluated: \"kept\"", later.Text);
    Assert.Contains("Console error: sticky", later.Text);
    Assert.Contains("Resource (fetch) failed: GET http://127.0.0.1:1/sticky", later.Text);
  }
}
