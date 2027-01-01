using Microsoft.Playwright;
using Urd.Backend.Tests.Support;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

[Trait("Category", "BrowserToolLoopback")]
[Collection(nameof(BrowserTestDriver.Navigation))]
public sealed class BrowserToolNavigationLoopbackTests(BrowserTestDriver driver) : BrowserLoopbackFixture(driver) {
  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task DirectDownloadReportsTheTransferInsteadOfAnAbortedNavigation(bool redirect) {
    Site.AddAttachment("/attachment", "report.txt", "saved report"u8.ToArray());
    if (redirect) {
      await NavigateAsync("/click");
      await Page.RouteAsync(Site.Url("/redirect"), route => route.FulfillAsync(new() {
        Status = 302, Headers = new Dictionary<string, string> { ["Location"] = Site.Url("/attachment?token=private") }
      }));
    }

    ToolOutput result = await NavigateAsync(redirect ? "/redirect" : "/attachment#fragment");

    Assert.False(result.IsError);
    Assert.Contains("Download started: report.txt", result.Text);
    Assert.DoesNotContain("aborted", result.Text);
    Assert.DoesNotContain("token=private", result.Text);
    Assert.Equal(redirect ? Site.Url("/click") : "about:blank", Page.Url);
    const string saved = "Saved download \"report.txt\" to \"";
    if (!result.Text.Contains(saved, StringComparison.Ordinal))
      result = await WaitForSnapshotTextAsync(saved);
    string path = result.Text.Split(saved)[1].Split('"')[0];
    Assert.Equal("saved report", await File.ReadAllTextAsync(path));
    Assert.DoesNotContain("aborted", (await CallAsync("tabs")).Text);
  }

  [Fact]
  public async Task AbortedDirectNavigationStillFailsAndReportsTheRequest() {
    await NavigateAsync("/click");
    await Page.RouteAsync(Site.Url("/abort"), route => route.AbortAsync("aborted"));

    await Assert.ThrowsAsync<PlaywrightException>(() => NavigateAsync("/abort"));

    await WaitForSnapshotTextAsync($"Main navigation request aborted: GET {Site.Url("/abort")}");
  }

  [Theory]
  [InlineData("press")]
  [InlineData("click")]
  public async Task NavigationTriggeredByAnActionReturnsTheLoadedDocument(string action) {
    Site.Add("/depart", """
      <!doctype html><html><body>
      <form action="/slow-arrival"><input autofocus aria-label="Search"></form>
      <a href="/slow-arrival">Depart</a>
      </body></html>
      """);
    Site.Add("/slow-arrival", """
      <!doctype html><html><head><script defer src="/arrival-script"></script></head>
      <body><h1>New document</h1><p id="status">Loading</p></body></html>
      """);
    TaskCompletionSource scriptRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    TaskCompletionSource releaseScript = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Site.Add("/arrival-script", "document.getElementById('status').textContent = 'Arrival ready';", () => {
      scriptRequested.TrySetResult();
      return releaseScript.Task.WaitAsync(StepTimeout);
    }, contentType: "text/javascript; charset=utf-8");
    ToolOutput before = await NavigateAsync("/depart");
    await Page.GetByRole(AriaRole.Textbox, new() { Name = "Search" }).FocusAsync();

    Task<ToolOutput> command = action == "press"
        ? CallAsync("press", ("key", "Enter"))
        : ClickAsync(before, "Depart");
    try {
      await scriptRequested.Task.WaitAsync(StepTimeout);
      Assert.False(command.IsCompleted);
    } finally {
      releaseScript.TrySetResult();
    }
    ToolOutput result = await command;

    Assert.Contains(Site.Url("/slow-arrival"), result.Text);
    Assert.Contains("New document", result.Text);
    Assert.Contains("Arrival ready", result.Text);
    Assert.DoesNotContain("Changed since browser call ", result.Text);
  }

  [Fact]
  public async Task AbortedNavigationDoesNotEndTheWaitForItsSameUrlReplacement() {
    await using BrowserLoopbackSite trigger = new();
    await trigger.StartAsync();
    TaskCompletionSource replace = new(TaskCreationOptions.RunContinuationsAsynchronously);
    trigger.Add("/replace", "", () => replace.Task.WaitAsync(StepTimeout));
    // Start a POST, then replace it with a GET to the same URL while the POST is still pending.
    Site.Add("/depart", $$"""
      <!doctype html><html><body>
      <form action="/arrival" method="post"
            onsubmit="fetch('{{trigger.Url("/replace")}}', { mode: 'no-cors' }).then(() => location.href = '/arrival')">
      <input aria-label="Depart"></form>
      </body></html>
      """);
    TaskCompletionSource firstRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    TaskCompletionSource firstAborted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    TaskCompletionSource replacementRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    int requests = 0;
    Site.Add("/arrival", "<h1>Replacement ready</h1>", () => {
      if (++requests == 1) {
        firstRequested.SetResult();
        return firstAborted.Task.WaitAsync(StepTimeout);
      }
      replacementRequested.TrySetResult();
      return release.Task.WaitAsync(StepTimeout);
    });
    await NavigateAsync("/depart");
    IPage page = Page;
    BrowserNavigation navigation = Interaction.Navigation;
    int version = navigation.Version;
    page.RequestFailed += (_, request) => {
      if (request is { IsNavigationRequest: true, Method: "POST", Failure: "net::ERR_ABORTED" }
          && request.Url == Site.Url("/arrival"))
        firstAborted.TrySetResult();
    };
    await page.GetByRole(AriaRole.Textbox, new() { Name = "Depart" }).FocusAsync();
    Task<ToolOutput> press = CallAsync("press", ("key", "Enter"));
    try {
      using var startDeadline = new CancellationTokenSource(StepTimeout);
      await firstRequested.Task.WaitAsync(startDeadline.Token);
      // The server can receive the POST before Chromium reports its navigation to the tracker.
      while (navigation.Version == version)
        await Task.Delay(10, startDeadline.Token);

      // Check the navigation wait itself: Playwright's snapshot can independently wait for commit.
      Task<NavigationWait> loading = navigation.WaitAfterAsync(version, allowGrace: false, CancellationToken.None);
      replace.SetResult();
      await Task.WhenAll(firstAborted.Task, replacementRequested.Task).WaitAsync(StepTimeout);
      await Assert.ThrowsAsync<TimeoutException>(() => loading.WaitAsync(TimeSpan.FromMilliseconds(500)));
    } finally {
      replace.TrySetResult();
      firstAborted.TrySetResult();
      release.SetResult();
    }

    ToolOutput result = await press;
    Assert.Contains($"Main navigation request aborted: POST {Site.Url("/arrival")} - net::ERR_ABORTED", result.Text);
    Assert.Contains("Replacement ready", result.Text);
    Assert.DoesNotContain("Navigation did not reach", result.Text);
  }

  [Fact]
  public async Task InPageClickDoesNotWaitForAnOutstandingRequest() {
    Site.Add("/background", """
      <!doctype html><html><body>
      <button onclick="fetch('/held'); document.getElementById('out').textContent = 'still here'">Fetch</button>
      <p id="out"></p>
      </body></html>
      """);
    TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Site.Add("/held", "held", () => release.Task.WaitAsync(StepTimeout));
    ToolOutput before = await NavigateAsync("/background");

    try {
      ToolOutput result = await ClickAsync(before, "Fetch")
          .WaitAsync(TimeSpan.FromSeconds(5));
      Assert.Contains("still here", result.Text);
      Assert.DoesNotContain("Navigation did not reach", result.Text);
    } finally {
      release.SetResult();
    }
  }

  [Fact]
  public async Task ActionNavigationReportsATimeoutWhenAHeadScriptBlocksTheNewBody() {
    var clock = new ManualProviderClock();
    NavigationClock = clock;
    Site.Add("/depart", "<a href='/stalled'>Depart</a><h1>Old document</h1>");
    Site.Add("/stalled", """
      <!doctype html><html><head><script src="/held"></script></head><body>New document</body></html>
      """);
    TaskCompletionSource requested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Site.Add("/held", "", () => {
      requested.SetResult();
      return release.Task.WaitAsync(StepTimeout);
    }, contentType: "text/javascript");
    ToolOutput before = await NavigateAsync("/depart");
    string @ref = RefFor(before.Text, "Depart");
    // The held script can be requested while Playwright is reporting the commit.
    // Subscribe before the click so the navigation cannot pass between those events.
    Task committed = Page.WaitForURLAsync(Site.Url("/stalled"), new() {
      WaitUntil = WaitUntilState.Commit, Timeout = 5000
    });
    Task<ToolOutput> click = CallAsync("click", ("ref", @ref));
    try {
      await Task.WhenAll(requested.Task.WaitAsync(TimeSpan.FromSeconds(5)), committed);
      TimeSpan timeout = await clock.NextDelayAsync();
      Assert.Equal(TimeSpan.FromSeconds(10), timeout);
      clock.Advance(timeout);
      ToolOutput result = await click.WaitAsync(StepTimeout);
      Assert.Contains($"Clicked {@ref}.", result.Text);
      Assert.Contains("Navigation did not reach DOMContentLoaded within 10 seconds", result.Text);
      Assert.Contains("Page view omitted", result.Text);
      Assert.DoesNotContain("Old document", result.Text);
      Assert.DoesNotContain("New document", result.Text);
    } finally {
      release.SetResult();
    }

    await WaitForSnapshotTextAsync("New document");
  }
}
