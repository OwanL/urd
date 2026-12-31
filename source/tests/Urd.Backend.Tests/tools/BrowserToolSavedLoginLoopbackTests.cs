using Microsoft.Playwright;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

[Trait("Category", "BrowserToolLoopback")]
[Collection(nameof(BrowserTestDriver.Pages))]
public sealed class BrowserToolSavedLoginLoopbackTests(BrowserTestDriver driver) : BrowserLoopbackFixture(driver, isolated: true) {
  [Fact]
  public async Task FillSavedLoginFollowsOnlyTheOwnersCurrentOriginAcrossNavigations() {
    var fill = new RecordingLoginFill("filled");
    SetSavedLoginFill(fill);
    const string http = "http://login.example.test";
    const string https = "https://login.example.test";
    IPage page = await NavigateToAsync(http + ":80/sign-in");
    IPage otherPage = await NavigateToAsync("https://other.example.test/sign-in", pageOwner: Guid.NewGuid());
    Assert.NotSame(page, otherPage);

    await CheckOrigin(http, http + ":8080", https);
    await page.GotoAsync(http + ":8080/sign-in");
    await CheckOrigin(http + ":8080", https + ":8080", http);
    await page.GotoAsync(https + ":443/sign-in");
    await CheckOrigin(https, "https://other.example.test", http);

    async Task CheckOrigin(string expected, params string[] mismatches) {
      Assert.Equal(expected + "/sign-in", page.Url);
      fill.Pages.Clear();
      fill.Origins.Clear();
      foreach (string mismatch in mismatches) {
        ToolOutput rejected = await CallAsync("fill_saved_login", ("origin", mismatch));
        Assert.Equal("site-changed", rejected.Text);
        Assert.Empty(fill.Pages);
        Assert.Empty(fill.Origins);
      }

      foreach (string status in new[] { "filled", "not-saved" }) {
        fill.Status = status;
        ToolOutput result = await CallAsync("fill_saved_login", ("origin", expected));
        Assert.Equal(status, result.Text);
      }
      Assert.Equal([page, page], fill.Pages);
      Assert.Equal([expected, expected], fill.Origins);
    }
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
