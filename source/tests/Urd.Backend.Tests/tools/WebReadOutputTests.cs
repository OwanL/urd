using System.Text;
using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

public sealed class WebReadOutputTests {
  [Fact]
  public async Task SmallHtmlReadIsInlineWithFinalUrlTitleMarkdownAndDetails() {
    var visit = new WebPageVisit(
      FinalUrl: "https://example.com/final", StatusCode: 200, ContentType: "text/html; charset=utf-8",
      Title: "Example article",
      Html: "<html><head><title>Example article</title></head><body><nav>junk navigation</nav>" +
        "<main><h1>Example article</h1><p>First paragraph with <a href=\"/related\">related page</a>.</p></main></body></html>",
      Body: null, ProxyFailure: null, TextSettled: true);
    ToolOutput result = await Present(visit);
    Assert.False(result.IsError, result.Text);
    Assert.StartsWith("web_read completed: https://example.com/final\nTitle: Example article\n\n# Example article", result.Text, StringComparison.Ordinal);
    Assert.Contains("[related page](https://example.com/related)", result.Text, StringComparison.Ordinal);
    Assert.DoesNotContain("junk navigation", result.Text, StringComparison.Ordinal);
    JsonElement details = result.Details!.Value;
    Assert.Equal("completed", details.GetProperty("status").GetString());
    Assert.Equal("html", details.GetProperty("kind").GetString());
    Assert.Equal(200, details.GetProperty("statusCode").GetInt32());
    Assert.Equal("https://example.com/source", details.GetProperty("url").GetString());
    Assert.Equal("Example article", details.GetProperty("title").GetString());
    Assert.False(details.GetProperty("previewOmitted").GetBoolean());
    Assert.Equal(JsonValueKind.Null, details.GetProperty("spillPath").ValueKind);
  }

  [Theory]
  [InlineData(429, "request-limit", "request limit", "failed", "rate-limited")]
  [InlineData(502, "upstream", "retrieve", "failed", "failed")]
  [InlineData(502, "content-encoding", "decode", "failed", "failed")]
  [InlineData(413, "body-limit", "size limit", "failed", "failed")]
  [InlineData(451, "destination", "public web", "blocked", "failed")]
  [InlineData(405, "read-only", "read-only", "blocked", "failed")]
  public async Task ProxyAndWebsiteFailuresWithTheSameStatusStayDistinct(int code, string reason,
      string explanation, string proxyStatus, string websiteStatus) {
    var visit = new WebPageVisit("https://example.com/final", code, "text/plain", "", null, null,
      WebProxyFailure.FromCode(reason), true);
    ToolOutput proxy = await Present(visit);
    ToolOutput website = await Present(visit with { ProxyFailure = null });
    Assert.Contains(explanation, proxy.Text, StringComparison.Ordinal);
    Assert.DoesNotContain("website returned", proxy.Text, StringComparison.Ordinal);
    Assert.Equal(proxyStatus, proxy.Details!.Value.GetProperty("status").GetString());
    Assert.Equal("proxy", proxy.Details.Value.GetProperty("failureSource").GetString());
    Assert.Equal(reason, proxy.Details.Value.GetProperty("reason").GetString());
    Assert.Contains($"website returned HTTP {code}", website.Text, StringComparison.Ordinal);
    Assert.Equal(websiteStatus, website.Details!.Value.GetProperty("status").GetString());
    Assert.Equal("website", website.Details.Value.GetProperty("failureSource").GetString());
    Assert.Null(website.Details.Value.GetProperty("reason").GetString());
  }

  [Fact]
  public async Task LargeReadWithFileAccessStillSpillsTheWholeExtraction() {
    string text = new string('x', WebReadLimits.InlineTextBytes) + "😀";
    ToolOutput result = await Present(new WebPageVisit("https://example.com/final", 200, "text/plain", "", null,
      Encoding.UTF8.GetBytes(text), null, true));
    string path = Assert.IsType<ToolOutputSpill>(result.Spill).Path;
    try {
      Assert.Contains(path, result.Text, StringComparison.Ordinal);
      Assert.Equal(text, await File.ReadAllTextAsync(path));
    } finally {
      File.Delete(path);
    }
  }

  [Fact]
  public async Task RenderedEmojiStayWithinThePagedDocumentByteBudget() {
    string html = new StringBuilder("<pre>").Insert(5, "😀", 3 * 1024 * 1024).Append("</pre>").ToString();
    var visit = new WebPageVisit("https://example.com/", 200, "text/html", "", html, null, null, true);
    var pages = new WebReadPages();
    ToolOutput first = await new WebReadOutput(pages).Present(visit, visit.FinalUrl, CancellationToken.None);
    JsonElement details = first.Details!.Value;
    Assert.True(details.GetProperty("extractionTruncated").GetBoolean());
    Assert.InRange(details.GetProperty("textBytes").GetInt64(), WebReadLimits.MaxInputBytes - 3, WebReadLimits.MaxInputBytes);
    Assert.Equal("a😀", WebReadOutput.Slice("a😀😀", 8));
    Assert.DoesNotContain('\uFFFD', first.Text);
    string cursor = details.GetProperty("nextCursor").GetString()!;
    var oversized = new WebReadDocument(visit.FinalUrl, visit, "html", "", new byte[WebReadLimits.MaxInputBytes + 1], false);
    Assert.Throws<ArgumentOutOfRangeException>(() => pages.Start(oversized));
    Assert.False(pages.Read(visit.FinalUrl, cursor).IsError);
  }

  [Fact]
  public async Task PdfTextIsExtractedAndScannedPdfsAreUnsupported() {
    var readable = new WebPageVisit("https://example.com/final", 200, "application/pdf", "", null,
      WebReadTestPdf.WithTextLayer(), null, true);
    ToolOutput text = await Present(readable);
    Assert.False(text.IsError, text.Text);
    Assert.Contains("web_read completed: https://example.com/final", text.Text, StringComparison.Ordinal);
    Assert.Contains("Hello web read", text.Text, StringComparison.Ordinal);
    var scanned = new WebPageVisit("https://example.com/final", 200, "application/pdf", "", null,
      WebReadTestPdf.WithoutTextLayer(), null, true);
    ToolOutput unsupported = await Present(scanned);
    Assert.True(unsupported.IsError);
    Assert.StartsWith("web_read unsupported: https://example.com/final", unsupported.Text, StringComparison.Ordinal);
    Assert.Contains("no text layer; scanned PDFs are unsupported", unsupported.Text, StringComparison.Ordinal);
  }

  private static Task<ToolOutput> Present(WebPageVisit visit) =>
    new WebReadOutput(new WebReadPages(), LocalReader.Lines).Present(visit, "https://example.com/source", CancellationToken.None);
}
