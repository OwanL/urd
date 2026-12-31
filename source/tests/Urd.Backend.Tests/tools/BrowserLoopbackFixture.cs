using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Urd.Backend.Tests.Support;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

public abstract class BrowserLoopbackFixture : IAsyncLifetime {
  protected static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(30);

  private readonly BrowserTestHost browser;
  private readonly bool ownsBrowser;
  private readonly ConcurrentBag<Task> browserCommands = [];
  private readonly Guid owner = Guid.NewGuid();
  private readonly HashSet<Guid> owners = [];
  private readonly ConcurrentBag<string> spills = [];
  private BrowserTool? tool;

  private protected BrowserLoopbackSite Site { get; } = new();
  private protected void SetSavedLoginFill(IBrowserLoginFill fill) {
    if (!ownsBrowser)
      throw new InvalidOperationException("Saved-login cases require an isolated browser profile.");
    browser.SavedLoginFill = fill;
  }
  private protected TimeProvider? NavigationClock { get; set; }
  private protected int ElementTimeoutMilliseconds { get; set; } = BrowserTool.DefaultElementTimeoutMilliseconds;

  private BrowserHost Host => browser.Host;

  protected BrowserLoopbackFixture(BrowserTestDriver driver, bool isolated = false) {
    ownsBrowser = isolated;
    browser = isolated ? new BrowserTestHost(driver) : driver.Stateless;
    owners.Add(owner);
    Site.Add("/click", """
      <!doctype html><html><body>
      <button onclick="document.getElementById('out').textContent = 'clicked'">Act</button>
      <div id="out">idle</div>
      </body></html>
      """);
    Site.Add("/dialog", """
      <!doctype html><html><body>
      <button onclick="alert('blocked')">Warn</button>
      </body></html>
      """);
    Site.Add("/prompt", """
      <!doctype html><html><body>
      <button onclick="document.getElementById('out').textContent = prompt('Name?', 'dflt') || 'none'">Ask</button>
      <div id="out">idle</div>
      </body></html>
      """);
    Site.Add("/alert-load", """
      <!doctype html><html><body>
      <script>alert('on load')</script><p>arrived</p>
      </body></html>
      """);
    Site.Add("/leaver", """
      <!doctype html><html><body>
      <button id="stay">Stay</button>
      <script>window.onbeforeunload = function () { return 'leave?'; }</script>
      </body></html>
      """);
    Site.Add("/targets", """
      <!doctype html><html><body style="margin:0">
      <button style="position:fixed;left:0;top:0;width:200px;height:100px"
          onclick="document.getElementById('out').textContent += 'A'">Origin</button>
      <div id="out"></div>
      </body></html>
      """);
    Site.Add("/grow", """
      <!doctype html><html><head><link rel="icon" href="data:,"></head><body>
      <p>parked: this information stays visible across edits, and must not be repeated in the update.</p>
      <p>The document also has a second unchanged paragraph to make a partial result worthwhile.</p>
      <p>This third bit of stationary content remains visible after the temporary button goes away.</p>
      <button onclick="document.getElementById('out').textContent = 'swapped'; document.getElementById('temp').remove()">Swap</button>
      <button id="temp">Temporary</button>
      <div id="out">initial</div>
      </body></html>
      """);
    Site.Add("/many-change", """
      <!doctype html><html><body>
      <button onclick="for (let i = 1; i <= 6; i++) document.getElementById('row-' + i).textContent = 'Updated row ' + i + ': ' + 'changed '.repeat(12)">Change most</button>
      <script>
        for (let row = 1; row <= 8; row++) {
          const button = document.createElement('button');
          button.id = `row-${row}`;
          button.textContent = `${row <= 6 ? 'Initial' : 'Stable'} row ${row}: ${'original '.repeat(12).trim()}`;
          document.body.append(button);
        }
      </script>
      </body></html>
      """);
    Site.Add("/reload", """
      <!doctype html><html><body>
      <ul><li>Venus</li><li>Earth</li><li>Mars</li></ul><button onclick="location.reload()">Reload</button>
      <button onclick="document.getElementById('out').textContent = 'marked'">Mark</button>
      <div id="out">blank</div>
      </body></html>
      """);
    Site.Add("/reorder", """
      <!doctype html><html><body>
      <p>An unchanged astronomy note: the objects are shown in their current order below.</p>
      <p>Observatories track the position and motion of these planets over many years.</p>
      <p>The list can be sorted without changing the surrounding page or opening a new tab.</p>
      <p>Choose a planet to see its name, or move the first item to the end of the list.</p>
      <ul id="list">
        <li><button onclick="document.getElementById('out').textContent += 'Mercury'">Mercury</button></li>
        <li><button onclick="document.getElementById('out').textContent += 'Venus'">Venus</button></li>
        <li><button onclick="document.getElementById('out').textContent += 'Earth'">Earth</button></li>
      </ul>
      <button onclick="document.getElementById('list').appendChild(document.getElementById('list').firstElementChild)">Move</button>
      <div id="out"></div>
      </body></html>
      """);
    Site.Add("/stale", """
      <!doctype html><html><body>
      <button onclick="document.getElementById('out').textContent = 'hit'">Target</button>
      <div id="out">quiet</div>
      </body></html>
      """);
    Site.Add("/elsewhere", """
      <!doctype html><html><body>
      <button onclick="document.getElementById('out').textContent = 'struck'">Fallback</button>
      <div id="out">quiet</div>
      </body></html>
      """);
    Site.Add("/flood", """
      <!doctype html><html><body>
      <button onclick="document.getElementById('out').textContent = 'mark applied'">Mark</button>
      <button onclick="flood()">Flood</button>
      <output id="out">pending</output>
      <section id="list" aria-label="Rows"></section>
      <script>
      function flood() {
        let html = '';
        // Keep the byte-overflow case while traversing fewer DOM nodes.
        for (let i = 1; i <= 100; i++)
          html += `<button>item-${String(i).padStart(4, '0')}: ${'ridge lantern '.repeat(50)}</button>`;
        document.getElementById('list').innerHTML = html;
      }
      </script>
      </body></html>
      """);
  }

  Task IAsyncLifetime.InitializeAsync() => Site.StartAsync();

  async Task IAsyncLifetime.DisposeAsync() {
    await using var site = Site;
    try {
      if (browserCommands.IsEmpty)
        return;
      IPage[] pages = owners.SelectMany(usedOwner => Host.Pages.List(usedOwner)).Select(page => page.Page).ToArray();
      try {
        foreach (Guid usedOwner in owners)
          await Host.CloseOwnerAsync(usedOwner);
      } catch {
        await browser.RetireAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        throw;
      }
      // Closing pages normally settles dispatched commands. Retire the whole driver if any
      // work outlived its page, so a timed-out case cannot affect the next case.
      if (pages.Any(page => !page.IsClosed) || browserCommands.Any(command => !command.IsCompleted))
        await browser.RetireAsync();
      Task drained = Task.WhenAll(browserCommands);
      await drained.WaitAsync(StepTimeout).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
      Assert.True(drained.IsCompleted, "Browser commands did not settle after their pages closed.");
    } finally {
      if (ownsBrowser)
        await browser.DisposeAsync();
      foreach (string spill in spills)
        File.Delete(spill);
    }
  }

  private protected BrowserInteraction Interaction => BrowserInteraction.For(Page);

  private protected Task<BrowserPage<IPage>> OpenPageAsync(Guid? pageOwner = null) {
    Guid target = pageOwner ?? owner;
    owners.Add(target);
    return WithinStepAsync(Host.OpenAsync(target, CancellationToken.None));
  }

  private protected async Task<IPage> NavigateToAsync(string url, string html = "<h1>sign-in page marker</h1>",
      Guid? pageOwner = null) {
    Guid target = pageOwner ?? owner;
    IPage page = (await OpenPageAsync(target)).Page;
    await page.RouteAsync("**/*", route => route.FulfillAsync(new() {
      Status = 200,
      ContentType = "text/html",
      Body = html
    }));
    await CallAsync(target, "navigate", CancellationToken.None, ("url", url));
    return page;
  }

  // Direct page access, bypassing the tool's drains, for arming page state between tool calls.
  protected IPage Page =>
      (Host.Pages.Selected(owner) ?? throw new InvalidOperationException("No page is open for this session.")).Page;

  protected string? ContextStamp { get; set; } = "history";
  protected Guid? ExecutionId { get; set; }
  protected Guid? RequestId { get; set; }
  protected string? CallId { get; set; }
  protected bool Background { get; set; }

  private protected Task<ToolOutput> NavigateAsync(string path, bool newTab = false) => newTab
      ? CallAsync("navigate", ("url", Site.Url(path)), ("new_tab", true))
      : CallAsync("navigate", ("url", Site.Url(path)));

  private protected Task<ToolOutput> ClickAsync(ToolOutput view, string label) =>
      CallAsync("click", ("ref", RefFor(view.Text, label)));

  private protected Task<ToolOutput> EvaluateAsync(string expression) => CallAsync("evaluate", ("expression", expression));

  private protected Task<ToolOutput> CallAsync(string action, params (string Name, JsonNode? Value)[] options) =>
      CallAsync(action, CancellationToken.None, options);

  private protected Task<ToolOutput> CallAsync(string action, CancellationToken cancellation,
      params (string Name, JsonNode? Value)[] options) => CallAsync(owner, action, cancellation, options);

  private async Task<ToolOutput> CallAsync(Guid pageOwner, string action, CancellationToken cancellation,
      params (string Name, JsonNode? Value)[] options) {
    JsonObject values = new() { ["action"] = action };
    foreach ((string name, JsonNode? value) in options)
      values[name] = value;
    var context = new HarnessToolContext(pageOwner, ExecutionId ?? pageOwner, CallId ?? Guid.NewGuid().ToString(), null!) {
      RequestId = RequestId ?? Guid.NewGuid(), BrowserContextStamp = ContextStamp, Background = Background
    };
    BrowserTool browserTool = tool ??= new(Host, NavigationClock, ElementTimeoutMilliseconds);
    ToolOutput result = await WithinStepAsync(browserTool.RunAsync(JsonSerializer.SerializeToElement(values), context, cancellation));
    // Production applies the shared output cap to every tool result; mirror it here so spill
    // behavior is exercised the way the model actually receives it.
    ToolOutput bounded = await ToolOutputLimit.ApplyAsync(result);
    if (!ReferenceEquals(result, bounded)) {
      foreach (string path in SpillPaths(bounded.Text))
        spills.Add(path);
    }
    return bounded;
  }

  private Task<T> WithinStepAsync<T>(Task<T> command) {
    browserCommands.Add(command);
    return command.WaitAsync(StepTimeout);
  }

  private protected async Task<ToolOutput> WaitForSnapshotTextAsync(string expected) {
    for (int attempt = 0; attempt < 20; attempt++) {
      ToolOutput snapshot = await CallAsync("snapshot");
      if (snapshot.Text.Contains(expected))
        return snapshot;
      await Task.Delay(100).ConfigureAwait(false);
    }
    throw new InvalidOperationException($"The snapshot never showed \"{expected}\".");
  }

  // Read the click log through the tool, not directly from the page.
  protected async Task<string> OutTextAsync() {
    ToolOutput result = await EvaluateAsync("document.getElementById('out').textContent");
    Assert.StartsWith("Evaluated: \"", result.Text);
    return result.Text["Evaluated: ".Length..].Split('\n')[0].Trim('"');
  }

  protected static string RefFor(string snapshot, string label) =>
      snapshot.Split('\n').Select(line => new { Line = line, Match = Regex.Match(line, @"\[ref=([fe\d]+)\]") })
          .Where(entry => entry.Match.Success && entry.Line.Contains(label))
          .Select(entry => entry.Match.Groups[1].Value)
          .FirstOrDefault() ?? throw new InvalidOperationException($"No [ref=] for \"{label}\" in:\n{snapshot}");

  protected static string[] SpillPaths(string result) => Regex.Matches(result, @"^\[Output truncated\. Full output: ([^\r\n]+)\]\n", RegexOptions.Multiline)
      .Select(match => match.Groups[1].Value).ToArray();
}
