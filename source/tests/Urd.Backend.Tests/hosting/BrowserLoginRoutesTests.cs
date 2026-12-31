using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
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
  public async Task LocalAndLanListenersShareEncryptedLoginsAndPromptIdentity() {
    const string lanHost = "192.168.1.3";
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
    CancellationToken cancellation = deadline.Token;
    using var database = new TemporaryDatabase("urd-browser-login-routes");
    using UrdStore store = TestProfileSecrets.Open(database.Path);
    string root = Path.GetDirectoryName(database.Path)!;
    var logins = new BrowserLogins(store.BrowserLogins);
    await using var sessions = new SessionManager(store, _ => throw new InvalidOperationException("Must not run."));
    sessions.ConfigureBrowser(root, logins, TestProfileSecrets.Protector);
    Guid owner = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    Guid other = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    string listPath = $"/api/sessions/{owner}/browser";

    // Exercise two independent route maps. Only the advertised LAN authority leaves loopback.
    var access = new LanAccess();
    await using WebApplication localApp = CreateViewer();
    await using WebApplication lanApp = CreateViewer();
    await localApp.StartAsync(cancellation);
    await lanApp.StartAsync(cancellation);
    using var local = CreateClient(localApp, "127.0.0.1");
    using var lan = CreateClient(lanApp, lanHost);
    using (HttpResponseMessage disabled = await lan.GetAsync(listPath, cancellation))
      Assert.Equal(HttpStatusCode.Forbidden, disabled.StatusCode);
    access.Replace([IPAddress.Parse(lanHost)]);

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

    // Keep the first site's logins and hints: navigating to a different host must not leak them.
    Assert.Empty(store.BrowserSites.List());
    await CheckSite("https://login.example.test", "http://login.example.test");
    access.Replace([IPAddress.Parse(lanHost)]);
    await CheckSite("http://second.example.test", "https://second.example.test");

    WebApplication CreateViewer() {
      var builder = WebApplication.CreateBuilder();
      builder.Services.ConfigureHttpJsonOptions(json => json.SerializerOptions.RespectRequiredConstructorParameters = true);
      builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
      WebApplication app = builder.Build();
      app.Use(next => new LocalBrowserGate(next, () => new Uri(app.Urls.Single()), access).InvokeAsync);
      app.UseWebSockets();
      app.MapBrowserViewer(sessions, logins);
      return app;
    }

    static HttpClient CreateClient(WebApplication app, string host) {
      var address = new Uri(app.Urls.Single());
      var client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = address };
      var origin = new UriBuilder(address) { Host = host }.Uri;
      client.DefaultRequestHeaders.Host = origin.Authority;
      client.DefaultRequestHeaders.Add("Origin", origin.GetLeftPart(UriPartial.Authority));
      client.DefaultRequestHeaders.Add("X-Urd-Client", "browser");
      return client;
    }

    async Task CheckSite(string site, string otherScheme) {
      var previous = store.BrowserSites.List();
      await page.GotoAsync(site + "/login").WaitAsync(cancellation);
      foreach (HttpClient client in new[] { local, lan }) {
        JsonElement list = await client.GetFromJsonAsync<JsonElement>(listPath, cancellation);
        Assert.True(list.GetProperty("savedLogins").GetBoolean());
        Assert.Equal(tab.Id, Assert.Single(list.GetProperty("pages").EnumerateArray()).GetProperty("id").GetGuid());
      }

      var separate = new BrowserLogin("other-scheme-user", "other-scheme-password");
      store.BrowserLogins.Save(otherScheme, separate);
      var saved = new BrowserLogin("dummy-viewer-user", "dummy-viewer-password");
      ILocator user = page.Locator("[name=user]");
      ILocator password = page.Locator("[name=pass]");
      await Check(lan, "fill", "not-saved");
      await user.FillAsync(saved.Username).WaitAsync(cancellation);
      await password.FillAsync(saved.Password).WaitAsync(cancellation);
      using (HttpResponseMessage foreign = await Send(lan, owner, "save", site, viewerOrigin: "https://foreign.example.test"))
        Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode);
      using (HttpResponseMessage wrongPage = await Send(lan, other, "save", site))
        Assert.Equal(HttpStatusCode.NotFound, wrongPage.StatusCode);
      using (HttpResponseMessage invalid = await Send(lan, owner, "save", "ftp://login.example.test"))
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
      using (HttpResponseMessage missingPrompt = await Send(lan, owner, "save-prompt", site))
        Assert.Equal(HttpStatusCode.BadRequest, missingPrompt.StatusCode);
      await Check(lan, "save", "site-changed", site + ":444");
      await Check(local, "save", "site-changed", otherScheme);
      await Check(lan, "fill", "site-changed", otherScheme);
      await Check(lan, "forget", "site-changed", otherScheme);
      Assert.Null(store.BrowserLogins.Read(site));
      Assert.Equal(previous, store.BrowserSites.List());
      await Check(lan, "save", "saved");
      Assert.Equal([new SavedSite(site, null), .. previous], store.BrowserSites.List());
      Assert.Equal(saved, store.BrowserLogins.Read(site));

      await page.GotoAsync("https://other.example.test/login").WaitAsync(cancellation);
      await Check(local, "fill", "site-changed");
      await Check(lan, "forget", "site-changed");
      Assert.Equal("", await password.InputValueAsync().WaitAsync(cancellation));
      await page.GotoAsync(site + "/another-login").WaitAsync(cancellation);
      await Check(lan, "fill", "filled");
      Assert.Equal(saved.Username, await user.InputValueAsync().WaitAsync(cancellation));
      Assert.Equal(saved.Password, await password.InputValueAsync().WaitAsync(cancellation));
      Assert.False(await page.EvaluateAsync<bool>("() => !!window.submitted").WaitAsync(cancellation));
      await Check(lan, "forget", "forgotten");
      Assert.Equal(separate, store.BrowserLogins.Read(otherScheme));
      await Check(local, "fill", "not-saved");

      using var viewer = new ClientWebSocket();
      viewer.Options.Proxy = null;
      viewer.Options.SetRequestHeader("Host", lan.DefaultRequestHeaders.Host!);
      viewer.Options.SetRequestHeader("Origin", $"http://{lan.DefaultRequestHeaders.Host}");
      var viewAddress = new UriBuilder(new Uri(lan.BaseAddress!, $"/browser-view/{owner}/{tab.Id}")) { Scheme = "ws" }.Uri;
      await viewer.ConnectAsync(viewAddress, cancellation);
      WebSocketReceiveResult frame = await viewer.ReceiveAsync(new ArraySegment<byte>(new byte[1024]), cancellation);
      Assert.Equal(WebSocketMessageType.Binary, frame.MessageType);

      const string landing = "https://landing.example.test/";
      await page.GotoAsync(site + "/sign-in").WaitAsync(cancellation);
      await page.EvaluateAsync("""
        landing => { document.querySelector('form').onsubmit = event => {
          event.preventDefault();
          location.assign(landing);
        }; }
        """, landing).WaitAsync(cancellation);
      await user.FillAsync(saved.Username).WaitAsync(cancellation);
      await password.FillAsync(saved.Password).WaitAsync(cancellation);
      Task redirected = page.WaitForURLAsync(landing, new() { WaitUntil = WaitUntilState.Commit });
      await page.GetByRole(AriaRole.Button, new() { Name = "Sign in" }).ClickAsync().WaitAsync(cancellation);
      await redirected.WaitAsync(cancellation);

      Guid saveOffer = await PromptAsync(lan, "save");
      Assert.Equal(saveOffer, await PromptAsync(local, "save"));
      Assert.Null(store.BrowserLogins.Read(site));
      await Check(lan, "save-prompt", "prompt-expired", "https://landing.example.test", saveOffer);
      store.BrowserSites.Observe(otherScheme, null, SiteEvidence.SavedLogin, null);
      await Check(lan, "save-prompt", "saved", promptId: saveOffer);
      Assert.Equal([site, otherScheme, .. previous.Select(hint => hint.Origin)],
          store.BrowserSites.List().Select(hint => hint.Origin));
      await Check(local, "save-prompt", "prompt-expired", promptId: saveOffer);
      Assert.Equal(saved, store.BrowserLogins.Read(site));
      Assert.Null(store.BrowserLogins.Read("https://landing.example.test"));

      await page.GotoAsync(site + "/sign-in").WaitAsync(cancellation);
      await password.ClickAsync().WaitAsync(cancellation);
      Guid fillOffer = await PromptAsync(lan, "fill");
      await Check(local, "dismiss-prompt", "dismissed", promptId: fillOffer);
      await Check(lan, "dismiss-prompt", "prompt-expired", promptId: fillOffer);
      Assert.Equal("", await password.InputValueAsync().WaitAsync(cancellation));
      await Check(local, "fill", "filled");
      Assert.Equal(saved.Password, await password.InputValueAsync().WaitAsync(cancellation));

      access.Disable();
      using HttpResponseMessage denied = await Send(lan, owner, "forget", site);
      Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
      Assert.Equal(saved, store.BrowserLogins.Read(site));

      async Task<Guid> PromptAsync(HttpClient client, string kind) {
        using var promptDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        promptDeadline.CancelAfter(TimeSpan.FromSeconds(5));
        while (true) {
          JsonElement list = await client.GetFromJsonAsync<JsonElement>(listPath, promptDeadline.Token);
          JsonElement prompt = Assert.Single(list.GetProperty("pages").EnumerateArray()).GetProperty("loginPrompt");
          if (prompt.ValueKind == JsonValueKind.Object) {
            Assert.Equal(kind, prompt.GetProperty("kind").GetString());
            Assert.Equal(site, prompt.GetProperty("origin").GetString());
            Assert.Equal(3, prompt.EnumerateObject().Count());
            return prompt.GetProperty("id").GetGuid();
          }
          await Task.Delay(50, promptDeadline.Token);
        }
      }

      async Task<HttpResponseMessage> Send(HttpClient client, Guid session, string action, string origin,
          Guid? promptId = null, string? viewerOrigin = null) {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/sessions/{session}/browser/{tab.Id}/login") {
          Content = promptId is { } id
              ? JsonContent.Create(new { action, origin, promptId = id })
              : JsonContent.Create(new { action, origin })
        };
        if (viewerOrigin is not null)
          request.Headers.Add("Origin", viewerOrigin);
        return await client.SendAsync(request, cancellation);
      }

      async Task Check(HttpClient client, string action, string expected, string? origin = null, Guid? promptId = null) {
        using HttpResponseMessage response = await Send(client, owner, action, origin ?? site, promptId);
        response.EnsureSuccessStatusCode();
        using JsonDocument payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellation));
        JsonProperty status = Assert.Single(payload.RootElement.EnumerateObject());
        Assert.Equal("status", status.Name);
        Assert.Equal(expected, status.Value.GetString());
      }
    }
  }
}
