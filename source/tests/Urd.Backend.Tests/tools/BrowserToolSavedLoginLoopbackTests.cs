using Microsoft.Playwright;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

[Trait("Category", "BrowserToolLoopback")]
[Collection(nameof(BrowserTestDriver.Pages))]
public sealed class BrowserToolSavedLoginLoopbackTests(BrowserTestDriver driver) : BrowserLoopbackFixture(driver) {
  [Fact]
  public async Task FillSavedLoginUsesTheSelectedOwnersPageAndCanonicalHttpsOrigin() {
    var fill = new RecordingLoginFill("filled");
    SavedLoginFill = fill;
    Guid otherOwner = Guid.NewGuid();
    const string loginUrl = "https://login.example.test:443/sign-in";
    IPage page = await NavigateToHttpsAsync(loginUrl);
    IPage otherPage = await NavigateToHttpsAsync("https://other.example.test/sign-in", pageOwner: otherOwner);

    ToolOutput result = await CallAsync("fill_saved_login", ("origin", "https://login.example.test"));

    Assert.Equal("filled", result.Text);
    Assert.Same(page, Assert.Single(fill.Pages));
    Assert.Equal("https://login.example.test", Assert.Single(fill.Origins));
    Assert.DoesNotContain(loginUrl, result.Text);
    Assert.DoesNotContain("other.example.test", result.Text);
    Assert.NotSame(otherPage, fill.Pages[0]);
  }

  [Fact]
  public async Task FillSavedLoginReturnsOnlyTheServiceStatusWithoutCapturingPageContent() {
    var fill = new RecordingLoginFill("not-saved");
    SavedLoginFill = fill;
    await NavigateToHttpsAsync("https://login.example.test/sign-in");

    ToolOutput result = await CallAsync("fill_saved_login", ("origin", "https://login.example.test"));

    Assert.Equal("not-saved", result.Text);
    Assert.DoesNotContain("sign-in page marker", result.Text);
    Assert.DoesNotContain("https://login.example.test", result.Text);
    Assert.Single(fill.Pages);
  }

  [Fact]
  public async Task SnapshotsRedactFilledPasswordsWithoutChangingTheForm() {
    const string origin = "https://login.example.test";
    const string username = "dummy-viewable-user";
    const string password = "dummy-password: keep this out";
    var fill = new RecordingLoginFill("filled", (page, site, cancellation) =>
        BrowserLoginForm.FillAsync(page, site, username, password, cancellation));
    SavedLoginFill = fill;
    IPage page = await NavigateToHttpsAsync(origin + "/sign-in", """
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
    SavedLoginFill = fill;
    await NavigateToHttpsAsync("https://login.example.test/sign-in");

    ToolOutput result = await CallAsync("fill_saved_login", ("origin", "https://other.example.test"));

    Assert.Equal("site-changed", result.Text);
    Assert.Empty(fill.Pages);
    Assert.Empty(fill.Origins);
  }

  private sealed class RecordingLoginFill(string status,
      Func<IPage, string, CancellationToken, Task<string>>? fill = null) : IBrowserLoginFill {
    public List<IPage> Pages { get; } = [];
    public List<string> Origins { get; } = [];

    public Task<string> FillAsync(IPage page, string origin, CancellationToken cancellation) {
      cancellation.ThrowIfCancellationRequested();
      Pages.Add(page);
      Origins.Add(origin);
      return fill?.Invoke(page, origin, cancellation) ?? Task.FromResult(status);
    }
  }
}
