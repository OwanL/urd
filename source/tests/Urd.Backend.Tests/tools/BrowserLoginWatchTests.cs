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

  [Theory]
  [InlineData("https", true, true)]
  [InlineData("https", false, false)]
  [InlineData("http", true, true)]
  [InlineData("http", false, false)]
  public async Task ObservesFocusAndTrustedSubmissionWithoutSubmittingTheForm(string scheme, bool preventNavigation,
      bool submitWithEnter) {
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
    string origin = $"{scheme}://login.example.test";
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
    await page.GotoAsync(origin + "/").WaitAsync(cancellation);
    await page.Locator("[name=user]").ClickAsync().WaitAsync(cancellation);
    BrowserLoginEvent focused = await focus.Task.WaitAsync(cancellation);
    Assert.Equal(origin, focused.Origin);
    Assert.Null(focused.Username);
    Assert.Null(focused.Password);
    await page.Locator("[name=user]").FillAsync("alice").WaitAsync(cancellation);
    await page.Locator("[name=password]").FillAsync("secret").WaitAsync(cancellation);
    Assert.Equal(origin + "/", page.Url);

    Task navigation = preventNavigation ? Task.CompletedTask :
        page.WaitForURLAsync(url => new Uri(url).GetLeftPart(UriPartial.Path) == origin + "/done");
    if (submitWithEnter)
      await page.Locator("[name=password]").PressAsync("Enter").WaitAsync(cancellation);
    else
      await page.Locator("button").ClickAsync().WaitAsync(cancellation);
    BrowserLoginEvent submitted = await submit.Task.WaitAsync(cancellation);
    Assert.Equal(origin, submitted.Origin);
    Assert.Equal("alice", submitted.Username);
    Assert.Equal("secret", submitted.Password);
    Assert.DoesNotContain("alice", submitted.ToString(), StringComparison.Ordinal);
    Assert.DoesNotContain("secret", submitted.ToString(), StringComparison.Ordinal);
    await navigation.WaitAsync(cancellation);
    if (preventNavigation)
      Assert.Equal(origin + "/", page.Url);
  }

  [Fact]
  public async Task OnlyObservesSafeFormsAsThePageReplacesItsLoginControls() {
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    CancellationToken cancellation = deadline.Token;
    IPage page = await context.NewPageAsync().WaitAsync(cancellation);
    var observed = new ConcurrentQueue<BrowserLoginEvent>();
    await BrowserLoginForm.WatchAsync(page, observed.Enqueue);
    await page.RouteAsync("**/*", route => route.FulfillAsync(new() {
      Status = 200, ContentType = "text/html", Body = "<!doctype html><body></body>"
    }));
    await page.GotoAsync("https://login.example.test/").WaitAsync(cancellation);
    // Flush the earlier focus and submit bindings before checking each negative case.
    await page.ExposeBindingAsync("flushObserved", (BindingSource _, JsonElement _) => Task.CompletedTask)
        .WaitAsync(cancellation);

    async Task TryLogin(string form = "", string password = "", string extra = "", string button = "") {
      string html = $"""
          <form {form} onsubmit="event.preventDefault()">
            <input name=user value=alice>{extra}<input name=password type=password value=secret {password}>
            <button {button}>Sign in</button>
          </form>
          """;
      await page.EvaluateAsync("html => { document.body.innerHTML = html; }", html).WaitAsync(cancellation);
      await page.Locator("[name=user]").ClickAsync().WaitAsync(cancellation);
      await page.Locator("button").ClickAsync().WaitAsync(cancellation);
      await page.EvaluateAsync("() => window.flushObserved(true)").WaitAsync(cancellation);
    }

    await TryLogin(form: "action='https://other.example.test/login'");
    Assert.Empty(observed);
    await TryLogin(password: "autocomplete=new-password");
    Assert.Empty(observed);
    await TryLogin(extra: "<input name=other>");
    Assert.Empty(observed);
    await TryLogin(button: "formaction='https://other.example.test/'");
    Assert.Empty(observed);
    await TryLogin();
    Assert.Equal(["focus", "submit"], observed.Select(item => item.Kind));
  }
}
