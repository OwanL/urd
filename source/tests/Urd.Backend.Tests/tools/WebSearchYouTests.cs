using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

public sealed class WebSearchYouTests {
  [Fact]
  public async Task MapsRankSnippetsAndPublishDatesIntoHits() {
    WebSearchSourceResult result = await SearchAsync("""
      {"result":{"content":[{"type":"text","text":"unused"}],"structuredContent":{"results":{"web":[
        {"url":"https://example.com/a","title":"Example A","description":"Desc A","snippets":["Snippet A1","Snippet A2"],"page_age":"2026-11-16T04:15:22"},
        {"url":"https://example.com/b","title":"Example B","description":"Desc B"}
      ]},"metadata":{"query":"q"}}},"jsonrpc":"2.0","id":2}
      """);

    Assert.Equal(WebSearchStatus.Completed, result.Status);
    Assert.Equal(2, result.Hits.Count);
    Assert.Equal(new WebSearchHit("Example A", "https://example.com/a", "Snippet A1", "2026-11-16T04:15:22", 1), result.Hits[0]);
    // Without excerpts the description carries the result.
    Assert.Equal(new WebSearchHit("Example B", "https://example.com/b", "Desc B", null, 2), result.Hits[1]);
  }

  [Fact]
  public async Task CallsYouSearchOnTheFreeProfile() {
    FakeMcpHandler handler = new();
    WebSearchSourceResult result = await SearchAsync(handler, "mcp specification", EmptyResults);

    Assert.Equal(WebSearchStatus.Completed, result.Status);
    Assert.All(handler.Requests, request => Assert.Equal("https://api.you.com/mcp/free", request.Uri.AbsoluteUri));
    string discover = Assert.Single(handler.Requests, request => request.Body.Contains("\"method\":\"server/discover\"")).Body;
    Assert.Contains("\"name\":\"urd\"", discover);
    string call = Assert.Single(handler.Requests, request => request.Body.Contains("\"method\":\"tools/call\"")).Body;
    Assert.Contains($"\"name\":\"{WebSearchYou.SearchToolName}\"", call);
    Assert.Contains("\"query\":\"mcp specification\"", call);
    Assert.Contains("\"count\":5", call);
    Assert.Contains("\"extraction\":\"none\"", call);
  }

  [Fact]
  public async Task MissingWebResultsCannotConfirmAnEmptySearch() {
    var missing = await SearchAsync("""
      {"result":{"content":[],"structuredContent":{"results":{}}},"jsonrpc":"2.0","id":2}
      """);
    var empty = await SearchAsync(EmptyResults);

    Assert.Equal(WebSearchStatus.Failed, missing.Status);
    Assert.Equal(WebSearchStatus.Completed, empty.Status);
    Assert.Empty(empty.Hits);
  }

  [Theory]
  [InlineData("Too many requests. Please try again later.")]
  [InlineData("You are being rate-limited. Try again later.")]
  [InlineData("rate_limit_exceeded")]
  [InlineData("Free search rate limit exceeded.")]
  [InlineData("Rate limit has been exceeded.")]
  [InlineData("You exceeded the rate limit.")]
  [InlineData("You have reached your daily rate limit.")]
  [InlineData("Your request has been throttled.")]
  public async Task RecognizesThrottlingInToolErrors(string message) {
    WebSearchSourceResult result = await SearchAsync($$"""
      {"result":{"content":[{"type":"text","text":"{{message}}"}],"isError":true},"jsonrpc":"2.0","id":2}
      """);

    Assert.Equal(WebSearchStatus.RateLimited, result.Status);
  }

  [Theory]
  [InlineData("Your request was not throttled.")]
  [InlineData("You are not rate-limited.")]
  [InlineData("Rate limit has not been exceeded.")]
  [InlineData("You have not reached your daily rate limit.")]
  [InlineData("Could not retrieve rate limit settings.")]
  [InlineData("Invalid query: too many requests per second")]
  [InlineData("Throttling is disabled.")]
  public async Task IncidentalMentionsDoNotPauseOtherSearches(string message) {
    var replies = new Queue<string>([$$"""
      {"result":{"content":[{"type":"text","text":"{{message}}"}],"isError":true},"jsonrpc":"2.0","id":2}
      """, EmptyResults]);
    var you = new WebSearchYou(() => new FakeMcpHandler { RespondToCall = () => FakeMcpHandler.JsonResponse(replies.Dequeue()) });

    Assert.Equal(WebSearchStatus.Failed, (await you.SearchAsync("first", default)).Status);
    Assert.Equal(WebSearchStatus.Completed, (await you.SearchAsync("next", default)).Status);
  }

  [Fact]
  public async Task ReportsRedirectOriginWithoutDisclosingOrFollowingItsTarget() {
    FakeMcpHandler handler = new();
    handler.RespondToCall = () => new HttpResponseMessage(HttpStatusCode.TemporaryRedirect) {
      Headers = { Location = new Uri("https://secret@other.example/secret?key=secret#secret") }
    };
    var result = await new WebSearchYou(() => handler).SearchAsync("query", default);

    Assert.Equal(WebSearchStatus.Failed, result.Status);
    Assert.Contains("307", result.Message);
    Assert.Contains("https://other.example", result.Message);
    Assert.DoesNotContain("secret", result.Message);
    Assert.All(handler.Requests, request => Assert.Equal("api.you.com", request.Uri.Host));
  }

  [Fact]
  public async Task ThrottledDiscoveryDoesNotSendTheQueryOrRetry() {
    var handler = new FakeMcpHandler { RespondToDiscovery = () => new HttpResponseMessage(HttpStatusCode.TooManyRequests) };
    var you = new WebSearchYou(() => handler);
    var first = await you.SearchAsync("first", default);
    var next = await you.SearchAsync("next", default);

    Assert.Equal(WebSearchStatus.RateLimited, first.Status);
    Assert.Contains("skipped", next.Message);
    Assert.Single(handler.Requests);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task RespectsRetryAfterWhileBingKeepsSearching(bool useDate) {
    var clock = new ManualProviderClock();
    RetryConditionHeaderValue retryAfter = useDate ? new(clock.GetUtcNow().AddMinutes(2)) : new(TimeSpan.FromMinutes(2));
    int attempts = 0;
    var you = new WebSearchYou(() => {
      attempts++;
      return new FakeMcpHandler {
        RespondToCall = () => attempts == 1 ? new HttpResponseMessage(HttpStatusCode.TooManyRequests) {
          Headers = { RetryAfter = retryAfter }
        } : FakeMcpHandler.JsonResponse(EmptyResults)
      };
    }, clock);
    var tool = new WebSearchTool(you.SearchAsync, (_, _) => Task.FromResult(new WebSearchSourceResult(WebSearchStatus.Completed,
        [new WebSearchHit("Bing result", "https://example.com/", "", null, 1)])));
    var context = new ToolContext("", Guid.NewGuid(), "call", false, _ => { });
    var arguments = JsonSerializer.SerializeToElement(new { query = "query" });
    var limited = await tool.RunAsync(arguments, context, default);
    Assert.Contains("You.com: rate-limited", limited.Text);
    clock.Advance(TimeSpan.FromSeconds(119));
    var partial = await tool.RunAsync(arguments, context, default);
    Assert.False(partial.IsError);
    Assert.Contains("skipped", partial.Text);
    Assert.Contains("Bing result", partial.Text);
    Assert.Equal(1, attempts);
    clock.Advance(TimeSpan.FromSeconds(1));
    var recovered = await tool.RunAsync(arguments, context, default);
    Assert.Contains("You.com: completed", recovered.Text);
    Assert.Equal(2, attempts);
  }

  [Fact]
  public async Task ReportsToolErrorsAsFailedWithTheServerMessage() {
    WebSearchSourceResult result = await SearchAsync("""
      {"result":{"content":[{"type":"text","text":"Input validation error: Invalid arguments for tool you-search: query: Query is required"}],"isError":true},"jsonrpc":"2.0","id":2}
      """);

    Assert.Equal(WebSearchStatus.Failed, result.Status);
    Assert.Empty(result.Hits);
    Assert.Contains("Query is required", result.Message, StringComparison.Ordinal);
  }

  [Fact]
  public async Task ToolKeepsYouHitsWhenBingFails() {
    FakeMcpHandler handler = new();
    const string reply = """
      {"result":{"content":[],"structuredContent":{"results":{"web":[{"url":"https://example.com/","title":"Result"}]}},"isError":false},"jsonrpc":"2.0","id":2}
      """;
    var tool = new WebSearchTool(
      (query, _) => SearchAsync(handler, query, reply),
      (_, _) => Task.FromResult(new WebSearchSourceResult(WebSearchStatus.Failed, [], "Chromium could not launch. Check the sandbox and retry.")));

    ToolOutput output = await tool.RunAsync(JsonSerializer.SerializeToElement(new { query = "test" }),
      new ToolContext("", Guid.NewGuid(), "call", false, _ => { }), CancellationToken.None);

    Assert.False(output.IsError);
    Assert.Contains("Partial results", output.Text);
    Assert.Contains("https://example.com/", output.Text);
    Assert.Contains("Check the sandbox and retry.", output.Text);
  }

  private const string EmptyResults =
    "{\"result\":{\"content\":[],\"structuredContent\":{\"results\":{\"web\":[]},\"metadata\":{}},\"isError\":false},\"jsonrpc\":\"2.0\",\"id\":2}";

  private static Task<WebSearchSourceResult> SearchAsync(string callReply) =>
      SearchAsync(new FakeMcpHandler(), "web search", callReply);

  private static Task<WebSearchSourceResult> SearchAsync(FakeMcpHandler handler, string query, string callReply) {
    handler.RespondToCall = () => FakeMcpHandler.JsonResponse(callReply);
    return new WebSearchYou(() => handler).SearchAsync(query, default);
  }

  // A socket-free streamable-HTTP fixture: records POSTs and answers each MCP method with a canned body.
  private sealed class FakeMcpHandler : HttpMessageHandler {
    private const string DiscoverReply =
      "{\"result\":{\"supportedVersions\":[\"2026-07-28\"],\"capabilities\":{\"tools\":{\"listChanged\":false}},\"instructions\":\"search\"," +
      "\"resultType\":\"complete\",\"ttlMs\":0,\"cacheScope\":\"private\",\"_meta\":{\"io.modelcontextprotocol/serverInfo\":{\"name\":\"You.com\",\"version\":\"4.1.0\"}}}," +
      "\"jsonrpc\":\"2.0\",\"id\":1}";

    internal List<(Uri Uri, string Body)> Requests { get; } = [];
    internal Func<HttpResponseMessage> RespondToDiscovery { get; init; } = () => JsonResponse(DiscoverReply);
    internal Func<HttpResponseMessage> RespondToCall { get; set; } = () => new HttpResponseMessage(HttpStatusCode.NotImplemented);

    internal static HttpResponseMessage JsonResponse(string body) =>
      new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
      string body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
      Requests.Add((request.RequestUri!, body));
      if (body.Contains("\"method\":\"server/discover\""))
        return RespondToDiscovery();
      if (body.Contains("\"method\":\"tools/call\""))
        return RespondToCall();
      return new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new StringContent("") };
    }
  }
}
