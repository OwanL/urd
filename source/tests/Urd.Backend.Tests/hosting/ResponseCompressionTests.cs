using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Core.Storage;
using Xunit;
using static Urd.Backend.Tests.Support.HttpTest;

namespace Urd.Backend.Tests.Hosting;

public sealed class ResponseCompressionTests {
  [Theory]
  [InlineData("gzip")]
  [InlineData("br")]
  public async Task CompressedEventsFlushTranscriptWhileStreamRemainsOpen(string encoding) {
    using var database = new TemporaryDatabase();
    Guid session;
    using (var store = UrdStore.Open(database.Path)) {
      session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
      TranscriptWorkFixture.Append(store, session, 0).Settle(store);
    }
    await using var server = new RunningServer(RunningServer.OptionsFor(database));
    await server.WaitForReadyAsync();
    using var request = new HttpRequestMessage(HttpMethod.Get, "/api/events");
    request.Headers.Add("X-Urd-Client", "browser");
    request.Headers.Add("Accept-Encoding", encoding);
    using var response = await server.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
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
    using var registered = await RequestAsync(server.Client, HttpMethod.Post, $"/api/events/{stream}",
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

  [Theory]
  [InlineData("gzip", "gzip")]
  [InlineData("br", "br")]
  [InlineData("gzip;q=0, br;q=0", null)]
  [InlineData(null, null)]
  public async Task JsonRespectsAcceptEncoding(string? accepted, string? expected) {
    using var database = new TemporaryDatabase();
    await using var server = new RunningServer(RunningServer.OptionsFor(database));
    await server.WaitForReadyAsync();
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
