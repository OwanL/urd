using System.Text;
using System.Text.Json;
using Urd.Core.Execution;
using Urd.Core.Providers;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

// Argument validation and failure settlement for web_read; content settlement lives in WebReadOutputTests.
public sealed class WebReadToolTests {
  private const string Url = "https://example.com/source";
  private static readonly ToolContext restricted = new(".", Guid.NewGuid(), "web-read-test", false, _ => { });

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task WithoutFileAccessPagesRoundTripTheSameExtractionWithoutRefetching(bool manyLines) {
    string text = manyLines ? "start" + new string('\n', 4200) + "end"
        : new string('a', 8191) + "😀" + new string('界', 2728) + "  \r\n\nend";
    var browser = new WebBrowser();
    await browser.DisposeAsync(); // Any attempted navigation fails.
    var tool = new WebReadTool(browser);
    ToolOutput first = await Start(tool, text);
    string cursor = Cursor(first);
    Assert.Null(first.Spill);
    Assert.Equal(JsonValueKind.Null, first.Details!.Value.GetProperty("spillPath").ValueKind);
    Assert.False(first.Details.Value.GetProperty("extractionTruncated").GetBoolean());
    Assert.Contains(cursor, first.Text, StringComparison.Ordinal);
    ToolOutput[] parallel = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => Continue(tool, cursor))));
    Assert.All(parallel, page => Assert.Equal(parallel[0].Text, page.Text));
    ToolOutput second = parallel[0];
    ToolOutput last = await Continue(tool, Cursor(second));
    Assert.Equal(JsonValueKind.Null, last.Details!.Value.GetProperty("nextCursor").ValueKind);
    Assert.Equal(text, Body(first) + Body(second) + Body(last));
  }

  private static string Body(ToolOutput page) {
    Assert.False(page.IsError, page.Text);
    Assert.True(ToolOutputLimit.Fits(page.Text));
    string body = page.Text.Split("\n\n", 2)[1];
    Assert.InRange(Encoding.UTF8.GetByteCount(body), 1, WebReadLimits.InlineTextBytes);
    return body;
  }

  [Theory]
  [InlineData(ModelFamily.OpenAI)]
  [InlineData(ModelFamily.Anthropic)]
  [InlineData(ModelFamily.Google)]
  public async Task ReaderAloneCanRetrieveAnOversizedLineWithoutRefetching(ModelFamily family) {
    var browser = new WebBrowser();
    await browser.DisposeAsync(); // A continuation must not navigate again.
    var tool = new WebReadTool(browser);
    var reader = FileToolVariants.For(new ReadTool(new FileMutationQueue()), family);
    AgentTool[] tools = [reader, tool];
    var context = restricted with {
      LocalReader = ToolInvoker.ResolveReader(tools, tools.Select(AgentToolDeclaration.Create).ToArray())
    };
    Assert.Equal(LocalReader.Lines, context.LocalReader);
    string text = new string('x', 59_997) + "end";
    ToolOutput first = await Start(tool, text, context);
    try {
      Assert.Null(first.Spill);
      var result = new StringBuilder(Body(first));
      ToolOutput page = first;
      while (page.Details!.Value.GetProperty("nextCursor").GetString() is string cursor) {
        Assert.True(result.Length < text.Length);
        page = await Continue(tool, cursor, context: context);
        result.Append(Body(page));
      }
      Assert.Equal(text, result.ToString());
    } finally {
      if (first.Spill is { } spill)
        File.Delete(spill.Path);
    }
  }

  [Fact]
  public async Task CursorsRequireTheOriginalUrlAndToolAndExpireAfterEviction() {
    var browser = new WebBrowser();
    await browser.DisposeAsync();
    var tool = new WebReadTool(browser);
    string text = new string('a', WebReadLimits.InlineTextBytes + 1);
    string cursor = Cursor(await Start(tool, text));
    Assert.True((await Continue(tool, cursor, "https://example.com/final")).IsError);
    Assert.True((await Continue(new WebReadTool(browser), cursor)).IsError);
    Assert.True((await Continue(tool, "/etc/passwd")).IsError);
    Assert.False((await Continue(tool, cursor)).IsError);
    for (int i = 0; i < 4; i++)
      await Start(tool, text);
    ToolOutput expired = await Continue(tool, cursor);
    Assert.True(expired.IsError);
    Assert.Contains("expired", expired.Text, StringComparison.Ordinal);
  }

  private static Task<ToolOutput> Start(WebReadTool tool, string text, ToolContext? context = null) =>
    tool.Present(new WebPageVisit("https://example.com/final", 200, "text/plain", "", null,
      Encoding.UTF8.GetBytes(text), null, true), Url, context ?? restricted, CancellationToken.None);

  private static Task<ToolOutput> Continue(WebReadTool tool, string cursor, string url = Url, ToolContext? context = null) =>
    tool.RunAsync(JsonSerializer.SerializeToElement(new { url, cursor }), context ?? restricted, CancellationToken.None);

  private static string Cursor(ToolOutput page) => page.Details!.Value.GetProperty("nextCursor").GetString()!;

  [Fact]
  public async Task NonPublicUrlsAreRejectedWithoutContactingTheBrowser() {
    var tool = new WebReadTool(new WebBrowser());
    foreach (string url in new[] { "file:///c:/data.txt", "ftp://example.com/file", "not a url", "example.com/page" }) {
      ToolOutput result = await Run(tool, new { url });
      Assert.True(result.IsError);
      Assert.Equal("web_read failed: url must be an absolute http(s) address.", result.Text);
    }
    ToolOutput credentialled = await Run(tool, new { url = "https://user@example.com/private" });
    Assert.True(credentialled.IsError);
    Assert.Equal("web_read failed: url must not carry credentials.", credentialled.Text);
  }

  [Fact]
  public async Task MissingUrlArgumentFailsWithoutContactingTheBrowser() {
    var tool = new WebReadTool(new WebBrowser());
    ToolOutput result = await Run(tool, new { });
    Assert.True(result.IsError);
    Assert.StartsWith("web_read failed:", result.Text, StringComparison.Ordinal);
    Assert.NotEqual("web_read failed: url must be an absolute http(s) address.", result.Text);
  }

  [Fact]
  public void TimeoutsIdentifyTheDeadlineWithoutGuessingFromTheMessage() {
    Check(WebTimeoutException.SlotQueue(), "slot-queue");
    Check(WebTimeoutException.Setup(), "browser-setup");
    Check(WebTimeoutException.Operation(), "browser-operation");
    Check(WebTimeoutException.PdfExtraction(), "pdf-extraction");
    Check(new TimeoutException(WebTimeoutException.SlotQueue().Message), null);

    static void Check(TimeoutException error, string? phase) {
      ToolOutput result = WebReadTool.Fault(error, CancellationToken.None);
      Assert.True(result.IsError);
      Assert.StartsWith("web_read timed out:", result.Text, StringComparison.Ordinal);
      JsonElement details = result.Details!.Value;
      Assert.Equal("timed-out", details.GetProperty("status").GetString());
      Assert.Equal(phase, details.GetProperty("phase").GetString());
      Assert.Equal(phase is null ? null : "urd", details.GetProperty("failureSource").GetString());
    }
  }

  [Fact]
  public void CancellationAndTransportFailuresAreNotTimeouts() {
    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    ToolOutput stopped = WebReadTool.Fault(new OperationCanceledException(), cancelled.Token);
    Assert.True(stopped.CancellationObserved);
    Assert.Equal("cancelled", stopped.Details!.Value.GetProperty("status").GetString());
    Assert.Equal("web_read cancelled.", WebReadTool.Fault(new OperationCanceledException(), CancellationToken.None).Text);

    ToolOutput failed = WebReadTool.Fault(new InvalidOperationException("boom"), CancellationToken.None);
    Assert.True(failed.IsError);
    Assert.Equal("web_read failed: boom", failed.Text);
  }

  [Fact]
  public void DescriptionDisclosesBrowserRenderingAndSpillBehaviour() {
    var tool = new WebReadTool(new WebBrowser());
    Assert.Equal("web_read", tool.Name);
    Assert.Contains("sandboxed browser session", tool.Description, StringComparison.Ordinal);
    Assert.Contains("temp file", tool.Description, StringComparison.Ordinal);
    JsonElement schema = tool.ParametersSchema;
    Assert.True(schema.GetProperty("properties").GetProperty("url").GetProperty("type").GetString() == "string");
    Assert.Equal("string", schema.GetProperty("properties").GetProperty("cursor").GetProperty("type").GetString());
    var required = schema.GetProperty("required");
    Assert.Equal("url", required.EnumerateArray().Single().GetString());
  }

  private static async Task<ToolOutput> Run(AgentTool tool, object arguments) =>
    await tool.RunAsync(JsonSerializer.SerializeToElement(arguments),
      new ToolContext(".", Guid.NewGuid(), "web-read-test", false, _ => { }), CancellationToken.None);
}
