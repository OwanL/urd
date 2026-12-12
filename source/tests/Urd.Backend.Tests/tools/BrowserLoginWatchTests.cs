using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Playwright;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

[Trait("Category", "BrowserToolLoopback")]
[Collection(BrowserLoginFormCases.Name)]
public sealed class BrowserLoginWatchTests(BrowserLoginFormFixture browser) : IAsyncLifetime {
  private IBrowserContext context = null!;

  async Task IAsyncLifetime.InitializeAsync() => context = await browser.NewContextAsync();
  Task IAsyncLifetime.DisposeAsync() => context?.CloseAsync() ?? Task.CompletedTask;

  private const string Origin = "https://login.example.test";

  [Theory]
  [InlineData(true, false)]
  [InlineData(true, true)]
  [InlineData(false, false)]
  [InlineData(false, true)]
  public async Task ObservesFocusAndTrustedSubmissionWithoutSubmittingTheForm(bool preventNavigation, bool submitWithEnter) {
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    CancellationToken cancellation = deadline.Token;
    IPage page = await context.NewPageAsync().WaitAsync(cancellation);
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

    Task navigation = preventNavigation ? Task.CompletedTask :
        page.WaitForURLAsync(url => new Uri(url).GetLeftPart(UriPartial.Path) == Origin + "/done");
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
    await navigation.WaitAsync(cancellation);
    if (preventNavigation)
      Assert.Equal(Origin + "/", page.Url);
  }

  [Theory]
  [InlineData("<form action='https://other.example.test/login' onsubmit='event.preventDefault()'><input name=user><input name=password type=password><button>Sign in</button></form>")]
  [InlineData("<form onsubmit='event.preventDefault()'><input name=user><input name=password type=password autocomplete=new-password><button>Sign in</button></form>")]
  [InlineData("<form onsubmit='event.preventDefault()'><input name=user><input name=other><input name=password type=password><button>Sign in</button></form>")]
  [InlineData("<form onsubmit='event.preventDefault()'><input name=user><input name=password type=password><button formaction='https://other.example.test/'>Sign in</button></form>")]
  public async Task DoesNotObserveUnsafeForms(string html) {
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    CancellationToken cancellation = deadline.Token;
    IPage page = await context.NewPageAsync().WaitAsync(cancellation);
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
    // Wait for a later binding on the same frame so any earlier event has been delivered.
    await page.ExposeBindingAsync("flushObserved", (BindingSource _, JsonElement _) => {
      return Task.CompletedTask;
    }).WaitAsync(cancellation);
    await page.EvaluateAsync("() => window.flushObserved(true)").WaitAsync(cancellation);
    Assert.Empty(observed);
  }
}
