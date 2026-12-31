using System.Text.Json;
using Microsoft.Playwright;
using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.Storage;
using Urd.Core.Tools;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Tools;

[Trait("Category", "BrowserToolLoopback")]
[Collection(nameof(BrowserTestDriver.Pages))]
public sealed class BrowserSitesLoopbackTests(BrowserTestDriver driver) {
  [Fact]
  public async Task LearnsOnlyDirectSuccessfulDestinationsAcrossRequestsAndRecognisesViewedSignIn() {
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
    CancellationToken cancellation = deadline.Token;
    using var database = new TemporaryDatabase();
    using UrdStore store = TestProfileSecrets.Open(database.Path);
    var logins = new BrowserLogins(store.BrowserLogins);
    await using var host = new BrowserHost(Path.GetDirectoryName(database.Path)!, _ => Task.FromResult(false),
        browserCache: Environment.GetEnvironmentVariable("URD_TEST_BROWSER_CACHE"), savedLoginFill: logins,
        secretProtector: TestProfileSecrets.Protector, launchSource: driver, sites: store.BrowserSites);
    var tool = new BrowserTool(host);
    const string work = "https://work.example.test:8080";
    const string login = "http://login.example.test";
    const string error = "https://error.example.test";
    const string frame = "https://frame.example.test";
    const string fill = "https://fill.example.test";
    Guid owner = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    IPage page = (await host.OpenAsync(owner, cancellation)).Page;
    await page.RouteAsync("**/*", route => {
      string url = route.Request.Url;
      string embed = url == work + "/embed" ? $"<iframe src='{frame}/'></iframe>" : "";
      return route.FulfillAsync(new() {
        Status = url.StartsWith(error, StringComparison.Ordinal) ? 403 : 200,
        ContentType = "text/html",
        Body = url.StartsWith(work, StringComparison.Ordinal)
            ? "<meta name=application-name content=Work>" + embed
            : """
              <title>Private user account</title>
              <form onsubmit="return false"><input autocomplete="username"><input type="password"><button>Submit</button></form>
              """
      });
    });

    // A single mistaken visit would admit either the error page or the embedded frame.
    store.BrowserSites.Observe(error, Guid.NewGuid(), SiteEvidence.SignIn, null);
    store.BrowserSites.Observe(frame, Guid.NewGuid(), SiteEvidence.SignIn, null);
    HarnessToolContext first = NextTurn();
    await Visit(first, error);
    await Visit(first, work, "/embed");
    await page.FrameLocator("iframe").Locator("button").WaitForAsync().WaitAsync(cancellation);
    Assert.Contains(page.Frames, child => child.Url == frame + "/");
    await Visit(first, login);
    var submitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var viewer = await logins.Prompts.WatchAsync(page, () => { }, origin => {
      host.ObserveLogin(page, origin, SiteEvidence.SignIn);
      submitted.TrySetResult();
    }, cancellation);
    await page.Locator("[autocomplete=username]").FillAsync("dummy").WaitAsync(cancellation);
    await page.Locator("[type=password]").FillAsync("dummy-password").WaitAsync(cancellation);
    await page.Locator("button").ClickAsync().WaitAsync(cancellation);
    await submitted.Task.WaitAsync(cancellation);
    await Visit(first, login);
    Assert.Empty(store.BrowserSites.List());

    HarnessToolContext second = NextTurn();
    await Visit(second, work);
    await Visit(second, login);
    Assert.Equal(new SavedSite(login, null), Assert.Single(store.BrowserSites.List()));
    HarnessToolContext third = NextTurn();
    await Visit(third, work);
    Assert.Equal([new SavedSite(work, "Work"), new SavedSite(login, null)], store.BrowserSites.List());
    await Visit(third, fill);
    store.BrowserLogins.Save(fill, new("dummy", "dummy-password"));
    Assert.Equal("filled", (await tool.RunAsync(JsonSerializer.SerializeToElement(new {
      action = "fill_saved_login", origin = fill
    }), third, cancellation)).Text);
    Assert.Equal(new SavedSite(fill, null), store.BrowserSites.List()[0]);

    HarnessToolContext NextTurn() {
      TranscriptWorkFixture turn = TranscriptWorkFixture.Append(store, owner, 0);
      turn.Settle(store);
      Guid run = turn.Run.ExecutionId;
      return new(owner, run, "visit", new ToolSessionServices(store.Sessions)) {
        RequestId = StoredExecutions.ReadRequests(database).Single(request => request.ExecutionId == run).RequestId
      };
    }

    Task<ToolOutput> Visit(HarnessToolContext context, string origin, string path = "/private?user=alice") =>
        tool.RunAsync(JsonSerializer.SerializeToElement(new { action = "navigate", url = origin + path }), context, cancellation);
  }
}
