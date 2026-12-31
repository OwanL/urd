using System.Net;
using Urd.Backend.Tests.Support;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class StaticAssetTests {
  [Theory]
  [InlineData("js", "text/javascript")]
  [InlineData("css", "text/css")]
  public async Task AssetsServeNegotiatedPublishedBytes(string extension, string mime) {
    string url = $"/assets/test-{Guid.NewGuid():N}-B558AHS_.{extension}";
    string file = Path.Join(AppContext.BaseDirectory, "wwwroot", url);
    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
    try {
      await File.WriteAllTextAsync(file, "identity");
      await File.WriteAllTextAsync(file + ".br", "brotli");
      await File.WriteAllTextAsync(file + ".gz", "gzip");
      using var database = new TemporaryDatabase();
      await using var server = new RunningServer(RunningServer.OptionsFor(database));
      await server.WaitForReadyAsync();
      foreach (var (accepted, encoding, bytes) in new[] {
        ("gzip, br", "br", "brotli"), ("gzip, br;q=0.4", "gzip", "gzip"),
        ("br;q=0, *", "gzip", "gzip"), ("br;q=0, gzip;q=0, *", null, "identity"),
        ("identity, gzip;q=0.5", null, "identity"), (null, null, "identity")
      }) {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (accepted != null)
          request.Headers.Add("Accept-Encoding", accepted);
        using var response = await server.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(bytes, await response.Content.ReadAsStringAsync());
        Assert.Equal(encoding, response.Content.Headers.ContentEncoding.SingleOrDefault());
        Assert.Equal(mime, response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("Accept-Encoding", response.Headers.Vary);
        Assert.Contains("immutable", response.Headers.CacheControl!.ToString());
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
      }
      using var head = new HttpRequestMessage(HttpMethod.Head, url);
      head.Headers.Add("Accept-Encoding", "br");
      using var metadata = await server.Client.SendAsync(head);
      Assert.Equal(6, metadata.Content.Headers.ContentLength);
      Assert.Equal("br", Assert.Single(metadata.Content.Headers.ContentEncoding));
      using var conditional = new HttpRequestMessage(HttpMethod.Get, url);
      conditional.Headers.Add("Accept-Encoding", "br");
      conditional.Headers.IfNoneMatch.Add(metadata.Headers.ETag!);
      using var cached = await server.Client.SendAsync(conditional);
      Assert.Equal(HttpStatusCode.NotModified, cached.StatusCode);
      Assert.Contains("Accept-Encoding", cached.Headers.Vary);
      File.Delete(file + ".br");
      using var fallback = new HttpRequestMessage(HttpMethod.Get, url);
      fallback.Headers.Add("Accept-Encoding", "gzip;q=0, *");
      using var dynamicResponse = await server.Client.SendAsync(fallback);
      Assert.Equal("br", Assert.Single(dynamicResponse.Content.Headers.ContentEncoding));
    } finally {
      File.Delete(file);
      File.Delete(file + ".br");
      File.Delete(file + ".gz");
    }
  }
}
