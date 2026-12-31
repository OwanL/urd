using Microsoft.Playwright;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

[Trait("Category", "BrowserToolLoopback")]
[Collection(BrowserLoginFormCases.Name)]
public sealed class BrowserLoginFormTests(BrowserLoginFormFixture browser) : IAsyncLifetime {
  private IBrowserContext context = null!;

  async Task IAsyncLifetime.InitializeAsync() => context = await browser.NewContextAsync();
  Task IAsyncLifetime.DisposeAsync() => context?.CloseAsync() ?? Task.CompletedTask;

  [Theory]
  [InlineData("http")]
  [InlineData("https")]
  public async Task ReadsAndFillsOnlyAnUnambiguousSameOriginLogin(string scheme) {
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    CancellationToken cancellation = deadline.Token;
    IPage page = await context.NewPageAsync().WaitAsync(cancellation);
    string origin = $"{scheme}://login.example.test";
    string otherSchemeOrigin = $"{(scheme == "https" ? "http" : "https")}://login.example.test";
    const string login = """
      <form action="/login" onsubmit="window.submitted = true; return false">
        <input type="text" name="other">
        <input type="email" autocomplete="username" name="user">
        <input type="password" autocomplete="current-password" name="password">
        <button>Sign in</button>
      </form>
      <script>
        window.events = [];
        document.querySelectorAll('input').forEach(input => {
          input.addEventListener('input', () => events.push(input.name + ':input'));
          input.addEventListener('change', () => events.push(input.name + ':change'));
        });
      </script>
      """;
    await page.RouteAsync("**/*", route => route.FulfillAsync(new() {
      Status = 200, ContentType = "text/html", Body = login
    }));
    await page.GotoAsync(origin + "/").WaitAsync(cancellation);
    Assert.Equal("empty-form", (await BrowserLoginForm.ReadAsync(page, origin, cancellation)).Status);
    Assert.Equal("filled", await BrowserLoginForm.FillAsync(page, origin, "alice", "secret", cancellation));
    BrowserLoginRead read = await BrowserLoginForm.ReadAsync(page, origin, cancellation);
    Assert.Equal("saved", read.Status);
    Assert.Equal("alice", read.Username);
    Assert.Equal("secret", read.Password);
    Assert.DoesNotContain("alice", read.ToString(), StringComparison.Ordinal);
    Assert.DoesNotContain("secret", read.ToString(), StringComparison.Ordinal);
    Assert.Equal(new[] { "user:input", "user:change", "password:input", "password:change" },
        await page.EvaluateAsync<string[]>("() => window.events").WaitAsync(cancellation));
    Assert.False(await page.EvaluateAsync<bool>("() => !!window.submitted").WaitAsync(cancellation));

    foreach (string mismatch in new[] { otherSchemeOrigin, $"{scheme}://other.example.test" }) {
      Assert.Equal("site-changed", (await BrowserLoginForm.ReadAsync(page, mismatch, cancellation)).Status);
      Assert.Equal("site-changed", await BrowserLoginForm.FillAsync(page, mismatch, "bad", "bad", cancellation));
    }
    Assert.Equal("alice", (await BrowserLoginForm.ReadAsync(page, origin, cancellation)).Username);

    await page.EvaluateAsync("() => document.querySelector('[name=user]').value = 'x'.repeat(513)").WaitAsync(cancellation);
    BrowserLoginRead oversize = await BrowserLoginForm.ReadAsync(page, origin, cancellation);
    Assert.Equal("empty-form", oversize.Status);
    Assert.Null(oversize.Username);
    Assert.Null(oversize.Password);
    await page.EvaluateAsync("""
      () => { document.querySelector('[name=user]').value = 'ok';
              document.querySelector('[name=password]').value = 'x'.repeat(1025); }
      """).WaitAsync(cancellation);
    Assert.Equal("empty-form", (await BrowserLoginForm.ReadAsync(page, origin, cancellation)).Status);

    foreach (string body in new[] {
      "<form><input><input type=password><input type=password></form>",
      "<form><input><input type=password autocomplete=new-password></form>",
      "<form><input><input><input type=password></form>",
      "<form action='https://other.example.test/login'><input><input type=password></form>",
      $"<form action='{otherSchemeOrigin}/login'><input><input type=password></form>",
      "<form id=login><input><input type=password></form><button form=login formaction='//other.example.test/login'>Submit</button>",
      "<form id=login><input><input type=password></form><input hidden type=password form=login>",
      "<input><input type=password>",
      "<form><input><fieldset disabled><input type=password></fieldset></form>",
      "<form style='opacity:0'><input><input type=password></form>"
    }) {
      // Replace the document at the same origin without another intercepted navigation.
      await page.SetContentAsync(body).WaitAsync(cancellation);
      Assert.Equal("no-form", (await BrowserLoginForm.ReadAsync(page, origin, cancellation)).Status);
      Assert.Equal("no-form", await BrowserLoginForm.FillAsync(page, origin, "alice", "secret", cancellation));
    }
  }
}
