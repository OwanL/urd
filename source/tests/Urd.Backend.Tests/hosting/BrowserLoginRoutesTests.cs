using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Playwright;
using Urd.Backend.Tests.Support;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.Tools;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

[Trait("Category", "BrowserToolLoopback")]
public sealed class BrowserLoginRoutesTests {
  [Fact]
  public async Task LocalViewerSavesFillsAndForgetsOnlyForItsOwnPageAndExactOrigin() {
    if (!OperatingSystem.IsWindows())
      return;

    const string site = "https://login.example.test";
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
    CancellationToken cancellation = deadline.Token;
    using var database = new TemporaryDatabase("urd-browser-login-routes");
    using UrdStore store = UrdStore.Open(database.Path);
    string root = Path.GetDirectoryName(database.Path)!;
    var logins = new WindowsBrowserLoginStore(root);
    await using var sessions = new SessionManager(store, _ => throw new InvalidOperationException("Must not run."));
    sessions.ConfigureBrowser(root);
    Guid owner = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    Guid other = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;

    var builder = WebApplication.CreateBuilder();
    builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
    await using WebApplication app = builder.Build();
    Uri? address = null;
    const string lanHost = "192.168.1.3";
    var lan = new LanAccess();
    lan.Replace([IPAddress.Parse(lanHost)]);
    app.Use(next => new LocalBrowserGate(next, () => address, lan).InvokeAsync);
    app.MapBrowserViewer(sessions, () => address, logins);
    await app.StartAsync(cancellation);
    address = new Uri(app.Urls.Single());
    using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = address };
    http.DefaultRequestHeaders.Add("X-Urd-Client", "browser");

    BrowserPage<IPage> tab = await sessions.BrowserHost!.OpenAsync(owner, cancellation);
    IPage page = tab.Page;
    await page.RouteAsync("**/*", route => route.FulfillAsync(new() {
      Status = 200, ContentType = "text/html", Body = """
        <form onsubmit="window.submitted = true; return false">
          <input name="user" autocomplete="username"><input name="pass" type="password">
          <button>Sign in</button>
        </form>
        """
    }));
    await page.GotoAsync(site + "/login").WaitAsync(cancellation);

    using JsonDocument list = await http.GetFromJsonAsync<JsonDocument>($"/api/sessions/{owner}/browser", cancellation)
        ?? throw new InvalidOperationException("Missing viewer response.");
    Assert.True(list.RootElement.GetProperty("savedLogins").GetBoolean());
    var lanAddress = new UriBuilder(address) { Host = lanHost }.Uri;
    using var lanListRequest = new HttpRequestMessage(HttpMethod.Get, $"/api/sessions/{owner}/browser");
    lanListRequest.Headers.Host = lanAddress.Authority;
    using HttpResponseMessage lanListResponse = await http.SendAsync(lanListRequest, cancellation);
    lanListResponse.EnsureSuccessStatusCode();
    using JsonDocument lanList = JsonDocument.Parse(await lanListResponse.Content.ReadAsStringAsync(cancellation));
    Assert.False(lanList.RootElement.GetProperty("savedLogins").GetBoolean());

    const string dummyUser = "dummy-viewer-user";
    const string dummyPassword = "dummy-viewer-password";
    ILocator user = page.Locator("[name=user]");
    ILocator password = page.Locator("[name=pass]");
    await Check("fill", "not-saved");
    await user.FillAsync(dummyUser).WaitAsync(cancellation);
    await password.FillAsync(dummyPassword).WaitAsync(cancellation);
    using (HttpResponseMessage remote = await Send(owner, "save", site, "https://foreign.example.test"))
      Assert.Equal(HttpStatusCode.Forbidden, remote.StatusCode);
    using (HttpResponseMessage remote = await Send(owner, "save", site, lanAddress.GetLeftPart(UriPartial.Authority), lanAddress.Authority))
      Assert.Equal(HttpStatusCode.Forbidden, remote.StatusCode);
    using (HttpResponseMessage foreign = await Send(other, "save", site))
      Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
    using (HttpResponseMessage invalid = await Send(owner, "save", "http://login.example.test"))
      Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    try {
      Assert.Null(logins.Read(site));
      await Check("save", "site-changed", site + ":444");
      await Check("save", "saved");
      Assert.Equal(new BrowserLogin(dummyUser, dummyPassword), logins.Read(site));

      await page.GotoAsync("https://other.example.test/login").WaitAsync(cancellation);
      await Check("fill", "site-changed");
      await Check("forget", "site-changed");
      Assert.Equal("", await password.InputValueAsync().WaitAsync(cancellation));
      await page.GotoAsync(site + "/another-login").WaitAsync(cancellation);
      await Check("fill", "filled");
      Assert.Equal(dummyUser, await user.InputValueAsync().WaitAsync(cancellation));
      Assert.Equal(dummyPassword, await password.InputValueAsync().WaitAsync(cancellation));
      Assert.False(await page.EvaluateAsync<bool>("() => !!window.submitted").WaitAsync(cancellation));
      await Check("forget", "forgotten");
      await Check("fill", "not-saved");
    } finally {
      logins.Forget(site);
    }

    async Task<HttpResponseMessage> Send(Guid session, string action, string origin, string? viewerOrigin = null, string? host = null) {
      using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/sessions/{session}/browser/{tab.Id}/login") {
        Content = JsonContent.Create(new { action, origin })
      };
      request.Headers.Host = host;
      request.Headers.Add("Origin", viewerOrigin ?? address.GetLeftPart(UriPartial.Authority));
      return await http.SendAsync(request, cancellation);
    }

    async Task Check(string action, string expected, string origin = site) {
      using HttpResponseMessage response = await Send(owner, action, origin);
      response.EnsureSuccessStatusCode();
      using JsonDocument payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellation));
      JsonProperty status = Assert.Single(payload.RootElement.EnumerateObject());
      Assert.Equal("status", status.Name);
      Assert.Equal(expected, status.Value.GetString());
    }
  }
}
