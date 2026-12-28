using Microsoft.Playwright;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

[Trait("Category", "BrowserToolLoopback")]
[Collection(nameof(BrowserTestDriver.Pages))]
public sealed class BrowserToolSavedLoginLoopbackTests(BrowserTestDriver driver) : BrowserLoopbackFixture(driver, isolated: true) {
  [Theory]
  [InlineData("http", 80)]
  [InlineData("https", 443)]
  public async Task FillSavedLoginUsesTheSelectedOwnersPageAndCanonicalOrigin(string scheme, int defaultPort) {
    var fill = new RecordingLoginFill("filled");
    SetSavedLoginFill(fill);
    Guid otherOwner = Guid.NewGuid();
    string origin = $"{scheme}://login.example.test";
    string loginUrl = $"{origin}:{defaultPort}/sign-in";
    IPage page = await NavigateToAsync(loginUrl);
    IPage otherPage = await NavigateToAsync($"{scheme}://other.example.test/sign-in", pageOwner: otherOwner);

    ToolOutput result = await CallAsync("fill_saved_login", ("origin", origin));

    Assert.Equal("filled", result.Text);
    Assert.Same(page, Assert.Single(fill.Pages));
    Assert.Equal(origin, Assert.Single(fill.Origins));
    Assert.DoesNotContain(loginUrl, result.Text);
    Assert.DoesNotContain("sign-in page marker", result.Text);
    Assert.DoesNotContain("other.example.test", result.Text);
    Assert.NotSame(otherPage, fill.Pages[0]);

    fill.Status = "not-saved";
    ToolOutput unavailable = await CallAsync("fill_saved_login", ("origin", origin));
    Assert.Equal("not-saved", unavailable.Text);
    Assert.DoesNotContain("sign-in page marker", unavailable.Text);
    Assert.DoesNotContain(origin, unavailable.Text);
    Assert.Equal([page, page], fill.Pages);
    Assert.Equal([origin, origin], fill.Origins);
  }

  [Fact]
  public async Task SnapshotsRedactFilledPasswordsWithoutChangingTheForm() {
    const string origin = "https://login.example.test";
    const string username = "dummy-viewable-user";
    const string password = "dummy-password: keep this out";
    var fill = new RecordingLoginFill("filled", (page, site, cancellation) =>
        BrowserLoginForm.FillAsync(page, site, username, password, cancellation));
    SetSavedLoginFill(fill);
    IPage page = await NavigateToAsync(origin + "/sign-in", """
      <form>
        <input autocomplete="username" aria-label="User name">
        <input id="secret" type="password" role="textbox" aria-label="Account password">
        <button aria-labelledby="secret">Sign in</button>
      </form>
      """);
    Assert.Equal("filled", (await CallAsync("fill_saved_login", ("origin", origin))).Text);

    ToolOutput full = await CallAsync("snapshot");
    Assert.Contains(username, full.Text);
    Assert.Contains("<redacted credentials>", full.Text);
    Assert.DoesNotContain("dummy-password", full.Text);
    string passwordRef = RefFor(full.Text, "Account password");
    ToolOutput scoped = await CallAsync("snapshot", ("ref", passwordRef));
    Assert.Contains("<redacted credentials>", scoped.Text);
    Assert.DoesNotContain(password, scoped.Text);
    Assert.Equal(password, await page.Locator("#secret").InputValueAsync());
  }

  [Fact]
  public async Task FillSavedLoginRejectsMismatchedOriginWithoutCallingTheFillService() {
    var fill = new RecordingLoginFill("filled");
    SetSavedLoginFill(fill);
    await CheckAsync("https://login.example.test", "https://other.example.test", "http://login.example.test");
    await CheckAsync("http://login.example.test", "http://login.example.test:8080");
    await CheckAsync("http://login.example.test:8080", "https://login.example.test:8080");

    async Task CheckAsync(string pageOrigin, params string[] savedOrigins) {
      await NavigateToAsync(pageOrigin + "/sign-in");
      Assert.Equal(pageOrigin + "/sign-in", Page.Url);
      foreach (string origin in savedOrigins) {
        ToolOutput result = await CallAsync("fill_saved_login", ("origin", origin));
        Assert.Equal("site-changed", result.Text);
        Assert.Empty(fill.Pages);
        Assert.Empty(fill.Origins);
      }
    }
  }

  [Theory]
  [InlineData("ftp://login.example.test")]
  [InlineData("http://login.example.test/path")]
  [InlineData("http://user@login.example.test")]
  public async Task FillSavedLoginRequiresAnExactWebOrigin(string origin) {
    await Assert.ThrowsAsync<ArgumentException>(() => CallAsync("fill_saved_login", ("origin", origin)));
  }

  private sealed class RecordingLoginFill(string status,
      Func<IPage, string, CancellationToken, Task<string>>? fill = null) : IBrowserLoginFill {
    public List<IPage> Pages { get; } = [];
    public List<string> Origins { get; } = [];
    public string Status { get; set; } = status;

    public Task<string> FillAsync(IPage page, string origin, CancellationToken cancellation) {
      cancellation.ThrowIfCancellationRequested();
      Pages.Add(page);
      Origins.Add(origin);
      return fill?.Invoke(page, origin, cancellation) ?? Task.FromResult(Status);
    }
  }
}
