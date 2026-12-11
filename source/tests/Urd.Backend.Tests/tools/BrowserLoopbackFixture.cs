using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Urd.Backend.Tests.Support;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

// xUnit creates a new instance per case. Only the Chromium install cache can be shared.
public abstract class BrowserLoopbackFixture : IAsyncLifetime {
  protected static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(30);

  private readonly string profileRoot = Path.Combine(Path.GetTempPath(), "urd-browser-tests", Guid.NewGuid().ToString("N"));
  private readonly Guid owner = Guid.NewGuid();
  private readonly ConcurrentBag<string> spills = [];
  private BrowserHost? host;
  private BrowserTool? tool;

  private protected BrowserLoopbackSite Site { get; } = new();
  private protected IBrowserLoginFill? SavedLoginFill { get; set; }

  private BrowserHost Host => host ??= new(profileRoot, _ => Task.FromResult(false),
      browserCache: Environment.GetEnvironmentVariable("URD_TEST_BROWSER_CACHE"), savedLoginFill: SavedLoginFill,
      secretProtector: TestProfileSecrets.Protector);

  protected BrowserLoopbackFixture() {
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
      <button style="position:fixed;right:0;bottom:0;width:200px;height:100px"
          onclick="document.getElementById('out').textContent += 'B'">Corner</button>
      <div id="out"></div>
      </body></html>
      """);
    Site.Add("/grow", """
      <!doctype html><html><body>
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
      <button id="row-1">Initial row 1: original original original original original original original original original original original original</button>
      <button id="row-2">Initial row 2: original original original original original original original original original original original original</button>
      <button id="row-3">Initial row 3: original original original original original original original original original original original original</button>
      <button id="row-4">Initial row 4: original original original original original original original original original original original original</button>
      <button id="row-5">Initial row 5: original original original original original original original original original original original original</button>
      <button id="row-6">Initial row 6: original original original original original original original original original original original original</button>
      <button id="row-7">Stable row 7: original original original original original original original original original original original original</button>
      <button id="row-8">Stable row 8: original original original original original original original original original original original original</button>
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
      <button onclick="disableRows()">Disable rows</button>
      <output id="out">pending</output>
      <section id="list" aria-label="Rows"></section>
      <script>
      function flood() {
        let html = '';
        for (let i = 1; i <= 600; i++)
          html += `<button>item-${String(i).padStart(4, '0')}: ${'ridge lantern '.repeat(6)}</button>`;
        document.getElementById('list').innerHTML = html;
      }
      function disableRows() {
        const rows = document.getElementById('list').children;
        for (let i = 0; i < 310; i++)
          rows[i].disabled = true;
      }
      </script>
      </body></html>
      """);
  }

  Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

  async Task IAsyncLifetime.DisposeAsync() {
    try {
      if (host is not null)
        await host.DisposeAsync();
    } finally {
      Site.Dispose();
      foreach (string spill in spills)
        File.Delete(spill);
      await DeleteProfileAsync();
    }
  }

  private async Task DeleteProfileAsync() {
    for (int attempt = 0; attempt < 5 && Directory.Exists(profileRoot); attempt++) {
      try {
        Directory.Delete(profileRoot, recursive: true);
        return;
      } catch (IOException) {
        await Task.Delay(200).ConfigureAwait(false);
      } catch (UnauthorizedAccessException) {
        return;
      }
    }
  }

  private protected BrowserInteraction Interaction => BrowserInteraction.For(Page);

  private protected Task<BrowserPage<IPage>> OpenPageAsync(Guid? pageOwner = null) =>
      Host.OpenAsync(pageOwner ?? owner, CancellationToken.None).WaitAsync(StepTimeout);

  private protected async Task<IPage> NavigateToHttpsAsync(string url, string html = "<h1>sign-in page marker</h1>",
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
    BrowserTool browser = tool ??= new(Host);
    ToolOutput result = await browser.RunAsync(JsonSerializer.SerializeToElement(values), context, cancellation)
        .WaitAsync(StepTimeout, CancellationToken.None);
    // Production applies the shared output cap to every tool result; mirror it here so spill
    // behavior is exercised the way the model actually receives it.
    ToolOutput bounded = await ToolOutputLimit.ApplyAsync(result);
    if (!ReferenceEquals(result, bounded)) {
      foreach (string path in SpillPaths(bounded.Text))
        spills.Add(path);
    }
    return bounded;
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
