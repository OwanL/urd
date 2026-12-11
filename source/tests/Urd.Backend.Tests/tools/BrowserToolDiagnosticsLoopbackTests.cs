using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

[Trait("Category", "BrowserToolLoopback")]
public sealed class BrowserToolDiagnosticsLoopbackTests : BrowserLoopbackFixture {
  [Fact]
  public async Task ConsoleErrorsAndFailedRequestsAreReportedOncePerDocument() {
    string url = Site.Url("/click");
    await CallAsync("navigate", ("url", url));
    const string expression = "async () => { console.error('noise'); await fetch('http://127.0.0.1:1/noise').catch(() => {}); return 'done'; }";

    ToolOutput first = await EvaluateAsync(expression);
    Assert.Contains("Console error: noise", first.Text);
    Assert.Contains("Failed request: GET http://127.0.0.1:1/noise", first.Text);
    ToolOutput repeated = await EvaluateAsync(expression);
    Assert.DoesNotContain("Console error:", repeated.Text);
    Assert.DoesNotContain("Failed request:", repeated.Text);
    await EvaluateAsync("location.hash = 'section'");
    ToolOutput sameDocument = await EvaluateAsync(expression);
    Assert.DoesNotContain("Console error:", sameDocument.Text);
    Assert.DoesNotContain("Failed request:", sameDocument.Text);
    ToolOutput fresh = await EvaluateAsync("console.error('new noise')");
    Assert.Contains("Console error: new noise", fresh.Text);
    Assert.DoesNotContain("Console error: noise", fresh.Text);

    await CallAsync("navigate", ("url", url));
    ToolOutput reloaded = await EvaluateAsync(expression);
    Assert.Contains("Console error: noise", reloaded.Text);
    Assert.Contains("Failed request: GET http://127.0.0.1:1/noise", reloaded.Text);
  }

  [Fact]
  public async Task DedupingKeysOnTrimmedTextSoLongMessageTailsDoNotReReport() {
    await NavigateAsync("/click");
    const string expression = """
      () => {
        const text = 'x'.repeat(600);
        console.error(text + 'A');
        console.error(text + 'B');
        return 'done';
      }
      """;

    ToolOutput reported = await EvaluateAsync(expression);

    // The two messages differ only past the trimmed prefix, so one shared key suppresses both.
    Assert.Single(Regex.Matches(reported.Text, "Console error: xxx"));
    Assert.Contains("Console error: xxx", reported.Text);
    Assert.Contains("...", reported.Text);
  }

  [Fact]
  public async Task DedupeSetsForgetOldKeysOnceBounded() {
    await NavigateAsync("/click");
    ToolOutput seeded = await EvaluateAsync("console.error('old-marker')");
    Assert.Contains("Console error: old-marker", seeded.Text);

    ToolOutput flooded = await EvaluateAsync("for (let i = 0; i < 600; i++) console.error('flood-' + i); 'flooded'");
    // The queue keeps only the newest burst.
    Assert.Contains("Console error: flood-599", flooded.Text);

    // The bounded set was cleared, so the marker is re-reported instead of being held forever.
    ToolOutput again = await EvaluateAsync("console.error('old-marker')");
    Assert.Contains("Console error: old-marker", again.Text);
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
    Assert.Contains("Failed request: GET " + failure, seeded.Text);

    // The old document waits on a fetch that is answered only after the next navigation
    // request arrives. A separate listener holds the navigation response until we check dedup.
    using BrowserLoopbackSite nextSite = new();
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
    Assert.DoesNotContain(repeated.FailedRequests, request => request.StartsWith("GET " + failure, StringComparison.Ordinal));
    Assert.Contains("Console error: pending noise", committed.Text);
    Assert.Contains("Failed request: GET " + failure, committed.Text);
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
    Assert.Contains("Failed request: GET http://127.0.0.1:1/sticky", later.Text);
  }

  [Fact]
  public async Task CancelledSnapshotKeepsItsDrainedDiagnosticsForTheNextAction() {
    await NavigateAsync("/click");
    await Page.EvaluateAsync("() => console.error('cancelled snapshot')");

    await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
        CallAsync("snapshot", new CancellationToken(true)));

    ToolOutput later = await EvaluateAsync("'kept'");
    Assert.Contains("Console error: cancelled snapshot", later.Text);
  }

  // The loopback site serves the download as an attachment, so Chromium starts a real download
  // from a main-frame navigation request that never commits a document.
  [Fact]
  public async Task DownloadsDoNotResetTheErrorMarkerForSameDocumentChanges() {
    Site.Add("/download", """
      <!doctype html><html><body>
      <button onclick="location.href = '/files/report.txt'">Get</button>
      </body></html>
      """);
    Site.AddAttachment("/files/report.txt", "report.txt", "saved report"u8.ToArray());
    ToolOutput navigated = await NavigateAsync("/download");
    ToolOutput seeded = await EvaluateAsync("console.error('sticky')");
    Assert.Contains("Console error: sticky", seeded.Text);

    ToolOutput result = await ClickAsync(navigated, "Get")
        .WaitAsync(TimeSpan.FromSeconds(5));
    Assert.DoesNotContain("Navigation did not reach", result.Text);
    if (!result.Text.Contains("Saved download", StringComparison.Ordinal))
      await WaitForSnapshotTextAsync("Saved download");

    // The download navigation never commits, so the same-document history must survive it.
    await EvaluateAsync("history.pushState(null, '', '#mark')");
    ToolOutput repeated = await EvaluateAsync("console.error('sticky')");
    Assert.DoesNotContain("Console error:", repeated.Text);
  }
}
