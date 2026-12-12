using System.Net;

namespace Urd.Core.Tools;

// The MCP transport drops response headers when it reports an HTTP failure.
internal sealed class WebSearchYouHandler(HttpMessageHandler inner, TimeProvider clock) : DelegatingHandler(inner) {
  internal WebSearchSourceResult? Failure { get; private set; }

  protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
    var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    if (response.StatusCode == HttpStatusCode.TooManyRequests) {
      var retry = response.Headers.RetryAfter;
      var wait = retry?.Delta ?? (retry?.Date - clock.GetUtcNow());
      Failure = new(WebSearchStatus.RateLimited, [], RetryAfter: wait);
    } else if ((int)response.StatusCode is >= 300 and < 400) {
      string origin = "unknown destination";
      if (response.Headers.Location is { } location && Uri.TryCreate(request.RequestUri, location, out var target)
          && target.Scheme is "http" or "https")
        origin = target.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
      Failure = new(WebSearchStatus.Failed, [], $"HTTP {(int)response.StatusCode} redirect to {origin} not followed.");
    }
    return response;
  }
}
