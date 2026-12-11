using System.Collections.Concurrent;
using Microsoft.Playwright;
using Urd.Backend.Tests.Support;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

[Trait("Category", "BrowserToolLoopback")]
public sealed class BrowserLoginWatchTests {
  private const string Origin = "https://login.example.test";

  [Theory]
  [InlineData(true, false)]
  [InlineData(true, true)]
  [InlineData(false, false)]
  [InlineData(false, true)]
  public async Task ObservesFocusAndTrustedSubmissionWithoutSubmittingTheForm(bool preventNavigation, bool submitWithEnter) {
    using var profile = new TemporaryDatabase("urd-browser-login-watch");
    await using var host = new BrowserHost(Path.GetDirectoryName(profile.Path)!, _ => Task.FromResult(false),
        browserCache: Environment.GetEnvironmentVariable("URD_TEST_BROWSER_CACHE"), secretProtector: TestProfileSecrets.Protector);
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    CancellationToken cancellation = deadline.Token;
    IPage page = (await host.OpenAsync(Guid.NewGuid(), cancellation)).Page;
    var focus = new TaskCompletionSource<BrowserLoginEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
    var submit = new TaskCompletionSource<BrowserLoginEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
    await BrowserLoginForm.WatchAsync(page, observed => {
      if (observed.Kind == "focus")
        focus.TrySetResult(observed);
      if (observed.Kind == "submit")
        submit.TrySetResult(observed);
    });
    string html = $"""
      <form action="/done" method="get" {(preventNavigation ? "onsubmit=\"event.preventDefault()\"" : "")}>
        <input name="user" autocomplete="username">
        <input name="password" type="password" autocomplete="current-password">
        <button>Sign in</button>
      </form>
      """;
    await page.RouteAsync("**/*", route => route.FulfillAsync(new() {
      Status = 200, ContentType = "text/html", Body = route.Request.Url.Contains("/done", StringComparison.Ordinal) ? "done" : html
    }));
    await page.GotoAsync(Origin + "/").WaitAsync(cancellation);
    await page.Locator("[name=user]").ClickAsync().WaitAsync(cancellation);
    BrowserLoginEvent focused = await focus.Task.WaitAsync(cancellation);
    Assert.Equal(Origin, focused.Origin);
    Assert.Null(focused.Username);
    Assert.Null(focused.Password);
    await page.Locator("[name=user]").FillAsync("alice").WaitAsync(cancellation);
    await page.Locator("[name=password]").FillAsync("secret").WaitAsync(cancellation);
    Assert.Equal(Origin + "/", page.Url);

    if (submitWithEnter)
      await page.Locator("[name=password]").PressAsync("Enter").WaitAsync(cancellation);
    else
      await page.Locator("button").ClickAsync().WaitAsync(cancellation);
    BrowserLoginEvent submitted = await submit.Task.WaitAsync(cancellation);
    Assert.Equal(Origin, submitted.Origin);
    Assert.Equal("alice", submitted.Username);
    Assert.Equal("secret", submitted.Password);
    Assert.DoesNotContain("alice", submitted.ToString(), StringComparison.Ordinal);
    Assert.DoesNotContain("secret", submitted.ToString(), StringComparison.Ordinal);
    if (!preventNavigation)
      await page.WaitForURLAsync("**/done**").WaitAsync(cancellation);
    else
      Assert.Equal(Origin + "/", page.Url);
  }

  [Theory]
  [InlineData("<form action='https://other.example.test/login' onsubmit='event.preventDefault()'><input name=user><input name=password type=password><button>Sign in</button></form>")]
  [InlineData("<form onsubmit='event.preventDefault()'><input name=user><input name=password type=password autocomplete=new-password><button>Sign in</button></form>")]
  [InlineData("<form onsubmit='event.preventDefault()'><input name=user><input name=other><input name=password type=password><button>Sign in</button></form>")]
  [InlineData("<form onsubmit='event.preventDefault()'><input name=user><input name=password type=password><button formaction='https://other.example.test/'>Sign in</button></form>")]
  public async Task DoesNotObserveUnsafeForms(string html) {
    using var profile = new TemporaryDatabase("urd-browser-login-watch-guard");
    await using var host = new BrowserHost(Path.GetDirectoryName(profile.Path)!, _ => Task.FromResult(false),
        browserCache: Environment.GetEnvironmentVariable("URD_TEST_BROWSER_CACHE"), secretProtector: TestProfileSecrets.Protector);
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    CancellationToken cancellation = deadline.Token;
    IPage page = (await host.OpenAsync(Guid.NewGuid(), cancellation)).Page;
    var observed = new ConcurrentQueue<BrowserLoginEvent>();
    await BrowserLoginForm.WatchAsync(page, observed.Enqueue);
    await page.RouteAsync("**/*", route => route.FulfillAsync(new() {
      Status = 200, ContentType = "text/html", Body = html
    }));
    await page.GotoAsync(Origin + "/").WaitAsync(cancellation);
    await page.Locator("[name=user]").ClickAsync().WaitAsync(cancellation);
    await page.Locator("[name=user]").FillAsync("alice").WaitAsync(cancellation);
    await page.Locator("[name=password]").FillAsync("secret").WaitAsync(cancellation);
    await page.Locator("button").ClickAsync().WaitAsync(cancellation);
    // Give an exposed binding time to report an unexpected event.
    await Task.Delay(300, cancellation);
    Assert.Empty(observed);
  }
}
