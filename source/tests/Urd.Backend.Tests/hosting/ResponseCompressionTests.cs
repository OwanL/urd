using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Urd.Backend.Tests.Support;
using Xunit;
using static Urd.Backend.Tests.Support.HttpTest;

namespace Urd.Backend.Tests.Hosting;

public sealed class ResponseCompressionTests {
  [Fact]
  public async Task CompressedEventsFlushTranscriptWhileStreamRemainsOpen() {
    using var database = new TemporaryDatabase();
    Guid session;
    using (var store = TestStore.Open(database)) {
      session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
      TranscriptWorkFixture.Append(store, session, 0).Settle(store);
    }
    await using var server = new RunningServer(RunningServer.OptionsFor(database));
    await server.WaitForReadyAsync();
    foreach (string encoding in new[] { "gzip", "br" })
      await AssertCompressedTranscriptAsync(server.Client, session, encoding);
  }

  [Fact]
  public async Task EventsPreferGzipOnTiesAndRespectAcceptEncodingQuality() {
    using var database = new TemporaryDatabase();
    await using var server = new RunningServer(RunningServer.OptionsFor(database));
    await server.WaitForReadyAsync();

    (string Accepted, string? Expected)[] cases = [
      ("br, gzip", "gzip"),
      ("gzip;q=0.5, br;q=0.5", "gzip"),
      ("gzip;q=0.4, br;q=0.8", "br"),
      ("gzip;q=0.8, br;q=0.4", "gzip"),
      ("gzip;q=0, br", "br"),
      ("gzip, br;q=0", "gzip"),
      ("gzip;q=0, br;q=0", null),
      ("gzip;q=0, *", "br"),
      ("br;q=0, *", "gzip"),
      ("gzip;q=0.4, *;q=0.8", "br"),
      ("gzip;q=0, br;q=0, *", null),
      ("identity, gzip;q=0.4, br;q=0.4", null)
    ];
    foreach ((string accepted, string? expected) in cases) {
      using var request = new HttpRequestMessage(HttpMethod.Get, "/api/events");
      request.Headers.Add("X-Urd-Client", "browser");
      request.Headers.Add("Accept-Encoding", accepted);
      using var response = await server.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
      Assert.Equal(HttpStatusCode.OK, response.StatusCode);
      Assert.Equal(expected, response.Content.Headers.ContentEncoding.SingleOrDefault());
    }
  }

  private static async Task AssertCompressedTranscriptAsync(HttpClient client, Guid session, string encoding) {
    using var request = new HttpRequestMessage(HttpMethod.Get, "/api/events");
    request.Headers.Add("X-Urd-Client", "browser");
    request.Headers.Add("Accept-Encoding", encoding);
    using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
    Assert.Equal(encoding, Assert.Single(response.Content.Headers.ContentEncoding));
    await using Stream compressed = await response.Content.ReadAsStreamAsync();
    await using Stream decoded = encoding == "gzip" ? new GZipStream(compressed, CompressionMode.Decompress)
        : new BrotliStream(compressed, CompressionMode.Decompress);
    using var reader = new StreamReader(decoded);
    using var deadline = new CancellationTokenSource(TestAsync.TestTimeout);
    var connected = await ReadEventAsync(reader, deadline.Token);
    Assert.Equal("connected", connected.Name);
    Guid stream = connected.Data.GetProperty("stream").GetGuid();
    Guid watch = Guid.NewGuid();
    using var registered = await RequestAsync(client, HttpMethod.Post, $"/api/events/{stream}",
        JsonContent.Create(new { open = new[] { session }, watched = new[] { session }, transcript = new {
          version = 4, command = 1, session, requestId = watch, target = new { kind = "tail" }
        } }));
    Assert.Equal(HttpStatusCode.NoContent, registered.StatusCode);
    while (true) {
      var frame = await ReadEventAsync(reader, deadline.Token);
      if (frame.Name == "transcriptSnapshot" && frame.Data.GetProperty("requestId").GetGuid() == watch) {
        Assert.Contains("answer", frame.Data.GetRawText(), StringComparison.Ordinal);
        break;
      }
    }
  }

  [Fact]
  public async Task JsonRespectsAcceptEncoding() {
    using var database = new TemporaryDatabase();
    await using var server = new RunningServer(RunningServer.OptionsFor(database));
    await server.WaitForReadyAsync();
    (string? Accepted, string? Expected)[] cases = [
      ("gzip", "gzip"),
      ("br", "br"),
      ("br, gzip", "br"),
      ("gzip;q=0.4, br;q=0.8", "br"),
      ("gzip;q=0.8, br;q=0.4", "gzip"),
      ("gzip;q=0, br;q=0", null),
      (null, null)
    ];
    foreach ((string? accepted, string? expected) in cases) {
      using var request = new HttpRequestMessage(HttpMethod.Get, "/api/sessions");
      request.Headers.Add("X-Urd-Client", "browser");
      if (accepted is not null)
        request.Headers.Add("Accept-Encoding", accepted);
      using var response = await server.Client.SendAsync(request);
      Assert.Equal(HttpStatusCode.OK, response.StatusCode);
      Assert.Equal(expected, response.Content.Headers.ContentEncoding.SingleOrDefault());
      if (accepted is not null)
        Assert.Contains("Accept-Encoding", response.Headers.Vary);
    }
  }

  private static async Task<(string Name, JsonElement Data)> ReadEventAsync(StreamReader reader,
      CancellationToken cancellationToken) {
    string? name = null;
    while (true) {
      string? line = await reader.ReadLineAsync(cancellationToken);
      Assert.NotNull(line);
      if (line.StartsWith("event: ", StringComparison.Ordinal))
        name = line[7..];
      if (line.StartsWith("data: ", StringComparison.Ordinal)) {
        Assert.NotNull(name);
        Assert.Equal("", await reader.ReadLineAsync(cancellationToken));
        using var data = JsonDocument.Parse(line[6..]);
        return (name, data.RootElement.Clone());
      }
    }
  }
}
