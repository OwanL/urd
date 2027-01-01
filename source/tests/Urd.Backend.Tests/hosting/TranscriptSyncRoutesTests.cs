using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Server;
using Xunit;
using static Urd.Backend.Tests.Support.HttpTest;

namespace Urd.Backend.Tests.Hosting;

public sealed class TranscriptSyncRoutesTests {
  [Fact]
  public async Task CombinedRegistrationWatchesChildThroughWatchedPrimary() {
    using var database = new TemporaryDatabase();
    Guid root, other, child;
    using (var store = TestStore.Open(database)) {
      root = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
      other = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
      child = store.Sessions.CreateSubagent(Guid.NewGuid(), root, "child").Id;
      TranscriptWorkFixture.Append(store, child, 0).Settle(store);
    }
    await using var server = new RunningServer(RunningServer.OptionsFor(database));
    await server.WaitForReadyAsync();
    using var page = await Page.OpenAsync(server.Client);
    Guid request = Guid.NewGuid();
    using var missingWatched = await RequestAsync(server.Client, HttpMethod.Post, $"/api/events/{page.Stream}",
        JsonContent.Create(new { open = new[] { root }, watched = Array.Empty<Guid>(), transcript = new {
          version = 4, command = 1, session = child, root, requestId = request, target = new { kind = "tail" }
        } }));
    Assert.Equal(HttpStatusCode.BadRequest, missingWatched.StatusCode);
    using var wrongRoot = await RequestAsync(server.Client, HttpMethod.Post, $"/api/events/{page.Stream}",
        JsonContent.Create(new { open = new[] { other }, watched = new[] { other }, transcript = new {
          version = 4, command = 1, session = child, root = other, requestId = request, target = new { kind = "tail" }
        } }));
    Assert.Equal(HttpStatusCode.Forbidden, wrongRoot.StatusCode);
    request = Guid.NewGuid();
    using var opened = await RequestAsync(server.Client, HttpMethod.Post, $"/api/events/{page.Stream}",
        JsonContent.Create(new { open = new[] { root }, watched = new[] { root }, transcript = new {
          version = 4, command = 2, session = child, root, requestId = request, target = new { kind = "tail" }
        } }));
    Assert.Equal(HttpStatusCode.NoContent, opened.StatusCode);
    var snapshot = Assert.Single(await page.BatchAsync("transcriptSnapshot", request));
    Assert.Equal(child, snapshot.GetProperty("session").GetGuid());
    Assert.Contains("answer", snapshot.GetRawText(), StringComparison.Ordinal);
  }

  [Fact]
  public async Task CommandsAreStreamScopedAndReconnectStartsASeparateBoard() {
    using var database = new TemporaryDatabase();
    await using var server = new RunningServer(RunningServer.OptionsForIsolatedWorkspace(database),
        createClient: () => new ScriptedChatClient(ScriptedResponses.Complete));
    await server.WaitForReadyAsync();
    using var created = await RequestAsync(server.Client, HttpMethod.Post, "/api/sessions", JsonBody("{}"));
    Assert.Equal(HttpStatusCode.Created, created.StatusCode);
    Guid session = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionId").GetGuid();
    using var first = await Page.OpenAsync(server.Client);
    using var second = await Page.OpenAsync(server.Client);
    using var legacy = await Page.OpenAsync(server.Client);
    using var legacyOpen = await RequestAsync(server.Client, HttpMethod.Post, $"/api/events/{legacy.Stream}",
        JsonContent.Create(new { open = new[] { session }, watched = Array.Empty<Guid>() }));
    Assert.Equal(HttpStatusCode.NoContent, legacyOpen.StatusCode);
    using var retired = await RequestAsync(server.Client, HttpMethod.Post, $"/api/events/{legacy.Stream}/transcript",
        JsonContent.Create(new { version = 3, session, requestId = Guid.NewGuid(), target = new { kind = "tail" } }));
    Assert.Equal(HttpStatusCode.BadRequest, retired.StatusCode);
    using var removedSupport = await RequestAsync(server.Client, HttpMethod.Get,
        $"/api/events/{legacy.Stream}/transcript/{Guid.NewGuid()}/support/{Guid.NewGuid()}");
    Assert.Equal(HttpStatusCode.NotFound, removedSupport.StatusCode);

    Assert.Equal(HttpStatusCode.Forbidden, await first.WatchStatusAsync(1, session));
    using var opened = await RequestAsync(server.Client, HttpMethod.Post, $"/api/events/{first.Stream}",
        JsonContent.Create(new { open = new[] { session }, watched = Array.Empty<Guid>() }));
    Assert.Equal(HttpStatusCode.NoContent, opened.StatusCode);
    Assert.Equal(HttpStatusCode.Conflict, await first.WatchStatusAsync(1, session));
    Assert.Equal(HttpStatusCode.Conflict, await first.ClearStatusAsync(1));
    using var legacyFlags = await RequestAsync(server.Client, HttpMethod.Post, $"/api/events/{first.Stream}/transcript",
        JsonContent.Create(new { version = 4, command = 2, session, requestId = Guid.NewGuid(),
          target = new { kind = "tail" }, knownBlocks = Array.Empty<object>() }));
    Assert.Equal(HttpStatusCode.BadRequest, legacyFlags.StatusCode);

    Guid firstWatch = Guid.NewGuid();
    Assert.Equal(HttpStatusCode.NoContent, await first.WatchStatusAsync(2, session, firstWatch));
    JsonElement firstSnapshot = Assert.Single(await first.BatchAsync("transcriptSnapshot", firstWatch));
    Assert.False(firstSnapshot.TryGetProperty("support", out _));
    Guid firstEpoch = firstSnapshot.GetProperty("epoch").GetGuid();

    Guid secondWatch = Guid.NewGuid();
    var transcript = new { version = 4, command = 1, requestId = secondWatch, session, target = new { kind = "tail" } };
    using var missingOpen = await RequestAsync(server.Client, HttpMethod.Post, $"/api/events/{second.Stream}",
        JsonContent.Create(new { open = Array.Empty<Guid>(), watched = Array.Empty<Guid>(), transcript }));
    Assert.Equal(HttpStatusCode.BadRequest, missingOpen.StatusCode);
    using var secondOpen = await RequestAsync(server.Client, HttpMethod.Post, $"/api/events/{second.Stream}",
        JsonContent.Create(new { open = new[] { session }, watched = Array.Empty<Guid>(), transcript }));
    Assert.Equal(HttpStatusCode.NoContent, secondOpen.StatusCode);
    JsonElement secondSnapshot = Assert.Single(await second.BatchAsync("transcriptSnapshot", secondWatch));
    Guid secondEpoch = secondSnapshot.GetProperty("epoch").GetGuid();
    Assert.NotEqual(firstEpoch, secondEpoch);
    Assert.False(secondSnapshot.TryGetProperty("support", out _));

    Assert.Equal(HttpStatusCode.Conflict, await first.WatchStatusAsync(1, session, Guid.NewGuid(), target: new("fraction", Fraction: 0.5)));
    Assert.Equal(HttpStatusCode.Conflict, await first.WatchStatusAsync(2, session, Guid.NewGuid(), target: new("fraction", Fraction: 0.5)));
    Guid submission = Guid.NewGuid();
    using var sent = await RequestAsync(server.Client, HttpMethod.Post, $"/api/sessions/{session}/message-submissions",
        JsonContent.Create(new UserMessageSubmission(submission, 0, "Transcript placement", TestLlmSelection.Default),
            options: TranscriptFrame.Json));
    Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
    await VerifyPlacementAsync(first, firstSnapshot, firstWatch, firstEpoch);
    await VerifyPlacementAsync(second, secondSnapshot, secondWatch, secondEpoch);
    Assert.Equal(HttpStatusCode.NoContent, await second.ClearStatusAsync(2));
    Assert.Equal(HttpStatusCode.Conflict, await second.WatchStatusAsync(1, session));
    first.Dispose();
    using var reconnect = await Page.OpenAsync(server.Client);
    using var reconnectOpen = await RequestAsync(server.Client, HttpMethod.Post, $"/api/events/{reconnect.Stream}",
        JsonContent.Create(new { open = new[] { session }, watched = Array.Empty<Guid>() }));
    Assert.Equal(HttpStatusCode.NoContent, reconnectOpen.StatusCode);
    Guid freshWatch = Guid.NewGuid();
    Assert.Equal(HttpStatusCode.NoContent, await reconnect.WatchStatusAsync(1, session, freshWatch));
    JsonElement fresh = Assert.Single(await reconnect.BatchAsync("transcriptSnapshot", freshWatch));
    Assert.NotEqual(firstEpoch, fresh.GetProperty("epoch").GetGuid());
    Assert.False(fresh.TryGetProperty("baseSequence", out _));
    Assert.Contains(fresh.GetProperty("placedInputIds").EnumerateArray(), item => item.GetGuid() == submission);

    async Task VerifyPlacementAsync(Page page, JsonElement snapshot, Guid request, Guid epoch) {
      long sequence = snapshot.GetProperty("sequence").GetInt64();
      while (true) {
        var parts = await page.BatchAsync("transcriptDelta", request);
        var delta = parts[0];
        Assert.Equal(epoch, delta.GetProperty("epoch").GetGuid());
        Assert.Equal(sequence, delta.GetProperty("baseSequence").GetInt64());
        Assert.Equal(++sequence, delta.GetProperty("sequence").GetInt64());
        if (!delta.GetProperty("placedInputIds").EnumerateArray().Any(item => item.GetGuid() == submission))
          continue;
        Assert.Contains(parts.SelectMany(part => part.GetProperty("window").GetProperty("rows").EnumerateArray()),
            row => row.GetProperty("entry").GetProperty("entry").GetProperty("entryId").GetGuid() == submission);
        return;
      }
    }
  }

  [Fact]
  public async Task DistantSeekReturnsBoundedPartsAndStaleRevisionCannotClaimSuccess() {
    using var database = new TemporaryDatabase();
    Guid session, placed, reply = Guid.NewGuid();
    // Seek the same long reply without committing a transaction per paragraph.
    string[] batches = Enumerable.Range(0, 75).Select(index => $"## Part {index}\n\n{new string('x', 2900)}🙂\n\n")
        .Chunk(5).Select(parts => string.Concat(parts)).ToArray();
    using (var store = TestStore.Open(database)) {
      session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
      var run = TranscriptWorkFixture.Begin(store, session);
      Guid request = TranscriptWorkFixture.StartRequest(store, run);
      for (int index = 0; index < batches.Length; index++)
        Assert.True(store.LlmResponses.Append(run, new(request, reply, index, batches[index], index == batches.Length - 1)));
      placed = Assert.Single(store.ReadTranscriptSyncPlacements(session, 0));
    }
    await using var server = new RunningServer(RunningServer.OptionsFor(database));
    await server.WaitForReadyAsync();
    using var page = await Page.OpenAsync(server.Client);
    using var opened = await RequestAsync(server.Client, HttpMethod.Post, $"/api/events/{page.Stream}",
        JsonContent.Create(new { open = new[] { session }, watched = new[] { session } }));
    Assert.Equal(HttpStatusCode.NoContent, opened.StatusCode);
    var target = new TranscriptWatchTarget("fraction", Fraction: 0.4);
    Guid watch = await page.WatchAsync(1, session, target);
    var parts = await page.BatchAsync("transcriptSnapshot", watch);
    Assert.True(parts.Length > 1);
    var anchor = parts[0].GetProperty("anchor");
    Assert.Equal(reply, anchor.GetProperty("entry").GetProperty("entryId").GetGuid());
    Assert.Equal(placed, Assert.Single(parts[0].GetProperty("placedInputIds").EnumerateArray()).GetGuid());
    Assert.InRange(anchor.GetProperty("utf8Offset").GetInt32(), 80_000, 95_000);
    var rows = parts.SelectMany(part => part.GetProperty("window").GetProperty("rows").EnumerateArray()).ToArray();
    var replyRow = Assert.Single(rows, row => row.GetProperty("entry").GetProperty("entry").GetProperty("entryId").GetGuid() == reply);
    Assert.Equal(263, replyRow.GetProperty("prefixWeight").GetInt64());
    long replyBytes = batches.Sum(batch => Encoding.UTF8.GetByteCount(batch));
    Assert.Equal(replyBytes + 256, replyRow.GetProperty("weight").GetInt64());
    var blocks = parts.SelectMany(part => part.GetProperty("window").GetProperty("blocks").EnumerateArray()).ToArray();
    Assert.InRange(blocks.Length, 1, 24);
    Assert.Equal(blocks.Length, blocks.Select(block => block.GetProperty("id").GetString()).Distinct().Count());
    var known = blocks.Select(block => new TranscriptBlockVersion(block.GetProperty("id").GetString()!,
        block.GetProperty("contentStamp").GetString()!)).ToArray();
    known[0] = known[0] with { ContentStamp = "not-exact" };
    var retained = new TranscriptRetainedBlocks(0, parts[0].GetProperty("formatterVersion").GetInt32(), known);
    Guid cached = await page.WatchAsync(2, session, target, retained);
    var cachedParts = await page.BatchAsync("transcriptSnapshot", cached);
    var cachedBlocks = cachedParts.SelectMany(part => part.GetProperty("window").GetProperty("blocks").EnumerateArray()).ToArray();
    Assert.Equal(blocks.Select(block => block.GetProperty("id").GetString()),
        cachedBlocks.Select(block => block.GetProperty("id").GetString()));
    Assert.True(cachedBlocks[0].TryGetProperty("kind", out _));
    Assert.All(cachedBlocks.Skip(1), block => Assert.Equal(2, block.EnumerateObject().Count()));
    Assert.False(cachedParts[0].TryGetProperty("replaceRange", out _));
    Assert.Equal(blocks.Length, cachedParts[0].GetProperty("window").GetProperty("blockCount").GetInt32());

    var before = parts[0].GetProperty("beforeCursor").GetString();
    Assert.False(string.IsNullOrEmpty(before));
    Guid neighbor = await page.WatchAsync(3, session, new("before", Cursor: before));
    var previous = await page.BatchAsync("transcriptSnapshot", neighbor);
    Assert.True(previous[0].GetProperty("anchor").GetProperty("utf8Offset").GetInt32() <=
        anchor.GetProperty("utf8Offset").GetInt32());

    Guid stale = await page.WatchAsync(4, session, new("anchor",
        new(Guid.NewGuid(), reply, TranscriptEntryKind.Text, 1), 0));
    var reset = await page.BatchAsync("transcriptReset", stale);
    Assert.Equal("targetUnavailable", reset[0].GetProperty("reason").GetString());
  }

  private sealed class Page(HttpClient client, HttpResponseMessage response, StreamReader reader) : IDisposable {
    internal Guid Stream { get; private set; }

    internal static async Task<Page> OpenAsync(HttpClient client) {
      var response = await RequestAsync(client, HttpMethod.Get, "/api/events", completionOption: HttpCompletionOption.ResponseHeadersRead);
      var page = new Page(client, response, new(await response.Content.ReadAsStreamAsync()));
      try {
        var connected = await page.EventAsync();
        Assert.Equal("connected", connected.Name);
        Assert.True(connected.Data.GetProperty("initialTranscript").GetBoolean());
        page.Stream = connected.Data.GetProperty("stream").GetGuid();
        return page;
      } catch {
        page.Dispose();
        throw;
      }
    }

    internal async Task<Guid> WatchAsync(long command, Guid session, TranscriptWatchTarget target,
        TranscriptRetainedBlocks? retained = null) {
      Guid request = Guid.NewGuid();
      Assert.Equal(HttpStatusCode.NoContent, await WatchStatusAsync(command, session, request, target, retained));
      return request;
    }

    internal async Task<HttpStatusCode> WatchStatusAsync(long command, Guid session, Guid? requestId = null,
        TranscriptWatchTarget? target = null, TranscriptRetainedBlocks? retained = null) {
      var request = new TranscriptWatchRequest(4, session, requestId ?? Guid.NewGuid(), target ?? TranscriptWatchTarget.Tail,
          Command: command, RetainedBlocks: retained);
      using var result = await RequestAsync(client, HttpMethod.Post, $"/api/events/{Stream}/transcript",
          JsonContent.Create(request, options: TranscriptFrame.Json));
      return result.StatusCode;
    }

    internal async Task<HttpStatusCode> ClearStatusAsync(long command) {
      using var result = await RequestAsync(client, HttpMethod.Post, $"/api/events/{Stream}/transcript",
          JsonContent.Create(new { version = 4, command }));
      return result.StatusCode;
    }

    internal async Task<JsonElement[]> BatchAsync(string expected, Guid request) {
      var parts = new List<JsonElement>();
      do {
        var (name, frame) = await EventAsync();
        if (!frame.TryGetProperty("requestId", out JsonElement id) || id.GetGuid() != request)
          continue;
        if (name == "transcriptProjection") {
          Assert.Equal(JsonValueKind.Null, frame.GetProperty("projection").GetProperty("error").ValueKind);
          continue;
        }
        Assert.Equal(expected, name);
        if (name == "transcriptReset")
          return [frame];
        Assert.Equal(parts.Count, frame.GetProperty("partIndex").GetInt32());
        parts.Add(frame);
      } while (parts.Count == 0 || parts.Count < parts[0].GetProperty("partCount").GetInt32());
      return parts.ToArray();
    }

    internal async Task<(string Name, JsonElement Data)> EventAsync() {
      using var deadline = new CancellationTokenSource(TestAsync.TestTimeout);
      string? name = null;
      while (true) {
        string? line = await reader.ReadLineAsync(deadline.Token);
        Assert.NotNull(line);
        if (line.StartsWith("event: ", StringComparison.Ordinal))
          name = line[7..];
        if (line.StartsWith("data: ", StringComparison.Ordinal)) {
          Assert.NotNull(name);
          Assert.Equal("", await reader.ReadLineAsync(deadline.Token));
          if (name.StartsWith("transcript", StringComparison.Ordinal))
            Assert.InRange(Encoding.UTF8.GetByteCount(line) + name.Length + 10, 1, TranscriptFrame.MaxBytes);
          using JsonDocument data = JsonDocument.Parse(line[6..]);
          return (name, data.RootElement.Clone());
        }
      }
    }

    public void Dispose() {
      reader.Dispose();
      response.Dispose();
    }
  }
}
