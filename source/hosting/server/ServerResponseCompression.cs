using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Urd.Server;

// Frequent flushes make Brotli expensive on the wire. Prefer gzip on ties only for event streams.
internal sealed class ServerResponseCompression(IServiceProvider services,
    IOptions<ResponseCompressionOptions> options, IOptions<GzipCompressionProviderOptions> gzipOptions,
    IOptions<BrotliCompressionProviderOptions> brotliOptions) : IResponseCompressionProvider {
  private readonly ResponseCompressionProvider standard = new(services, options);
  private readonly GzipCompressionProvider gzip = new(gzipOptions);
  private readonly BrotliCompressionProvider brotli = new(brotliOptions);

  public ICompressionProvider? GetCompressionProvider(HttpContext context) {
    bool events = MediaTypeHeaderValue.TryParse(context.Response.ContentType, out var type)
        && type.MediaType.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase);
    if (!events && !PrecompressedAssets.Matches(context.Request.Path))
      return standard.GetCompressionProvider(context);
    return PreferredEncoding(context.Request, preferGzip: events) switch {
      "gzip" => gzip,
      "br" => brotli,
      _ => null
    };
  }

  internal static string? PreferredEncoding(HttpRequest request, bool preferGzip = false) {
    // The framework's wildcard candidate can override even an explicit q=0. Use it only for
    // unlisted codings, keeping the framework's typed parser and response eligibility checks.
    var accepted = request.GetTypedHeaders().AcceptEncoding;
    double wildcard = Quality("*") ?? 0;
    double gzipQuality = Quality("gzip") ?? wildcard;
    double brotliQuality = Quality("br") ?? wildcard;
    double best = Math.Max(gzipQuality, brotliQuality);
    if (best == 0 || Quality("identity") > best)
      return null;
    bool useGzip = preferGzip ? gzipQuality >= brotliQuality : gzipQuality > brotliQuality;
    return useGzip ? "gzip" : "br";

    double? Quality(string name) => accepted.Where(item => item.Value.Equals(name, StringComparison.OrdinalIgnoreCase))
        .Max(item => (double?)(item.Quality ?? 1));
  }

  public bool ShouldCompressResponse(HttpContext context) => standard.ShouldCompressResponse(context);

  public bool CheckRequestAcceptsCompression(HttpContext context) => standard.CheckRequestAcceptsCompression(context);
}
