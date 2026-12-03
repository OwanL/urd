using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.TranscriptProjection;
using Urd.Server;
using Xunit;
using static Urd.Backend.Tests.Support.HttpTest;

namespace Urd.Backend.Tests.Hosting;

public sealed class TranscriptSyncRoutesTests {
  [Fact]
  public async Task RealStreamSharesOrderedPlacementAndReplaysThroughReconciledHead() {
    using var database = new TemporaryDatabase();
    await using var server = new RunningServer(RunningServer.OptionsForIsolatedWorkspace(database),
        createClient: () => new ScriptedChatClient(ScriptedResponses.Complete));
    await server.WaitForReadyAsync();
    using var created = await RequestAsync(server.Client, HttpMethod.Post, "/api/sessions", JsonBody("{}"));
    Assert.Equal(HttpStatusCode.Created, created.StatusCode);
    Guid session = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionId").GetGuid();
    using var first = await Page.OpenAsync(server.Client);
    using var second = await Page.OpenAsync(server.Client);
    Guid firstWatch = await first.WatchAsync(session, TranscriptWatchTarget.Tail);
    Guid secondWatch = await second.WatchAsync(session, TranscriptWatchTarget.Tail);
    JsonElement initial = Assert.Single(await first.BatchAsync("transcriptSnapshot", firstWatch));
    JsonElement peer = Assert.Single(await second.BatchAsync("transcriptSnapshot", secondWatch));
    var cursor = Cursor(initial);
    Assert.Equal(cursor, Cursor(peer));
    Assert.Equal(JsonValueKind.Null, initial.GetProperty("snapshot").GetProperty("unsettledExecutionId").ValueKind);
    Assert.Empty(initial.GetProperty("window").GetProperty("blocks").EnumerateArray());

    // The existing registration can arrive after the explicit transcript registration.
    using var ordinary = await RequestAsync(server.Client, HttpMethod.Post, $"/api/events/{first.Stream}",
        JsonContent.Create(new { open = new[] { session }, watched = Array.Empty<Guid>() }));
    Assert.Equal(HttpStatusCode.NoContent, ordinary.StatusCode);
    Guid submission = Guid.NewGuid();
    using var sent = await RequestAsync(server.Client, HttpMethod.Post, $"/api/sessions/{session}/message-submissions",
        JsonContent.Create(new UserMessageSubmission(submission, 0, "ordered input", TestLlmSelection.Default),
            options: TranscriptFrame.Json));
    Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
    var receipt = await sent.Content.ReadFromJsonAsync<UserMessageReceipt>(TranscriptFrame.Json);
    Assert.Equal(MessageAcceptance.Accepted, receipt!.Acceptance);

    TranscriptResumeCursor firstPlacement = await PlacementAsync(first, firstWatch, cursor);
    Assert.Equal(firstPlacement, await PlacementAsync(second, secondWatch, cursor));
    using var resumed = await Page.OpenAsync(server.Client);
    Guid resumedWatch = await resumed.WatchAsync(session, TranscriptWatchTarget.Tail, cursor);
    TranscriptResumeCursor replayed = await PlacementAsync(resumed, resumedWatch, cursor);
    Assert.Equal(firstPlacement, replayed);
    long applied = replayed.Sequence;
    bool caughtUp = false;
    while (!caughtUp) {
      var (name, data) = await resumed.EventAsync();
      if (name == "transcriptDelta")
        Assert.Equal(applied + 1, Cursor(data).Sequence);
      else
        Assert.Equal("transcriptHeartbeat", name);
      applied = Cursor(data).Sequence;
      caughtUp = name == "transcriptHeartbeat";
    }

    async Task<TranscriptResumeCursor> PlacementAsync(Page page, Guid watch, TranscriptResumeCursor baseline) {
      while (true) {
        var batch = await page.BatchAsync("transcriptDelta", watch);
        JsonElement frame = batch[0];
        var next = Cursor(frame);
        Assert.Equal(baseline.Sequence + 1, next.Sequence);
        Assert.Equal(cursor.Epoch, next.Epoch);
        if (frame.GetProperty("placedInputIds").EnumerateArray().Any(item => item.GetGuid() == submission)) {
          Assert.Contains(batch.SelectMany(part => part.GetProperty("window").GetProperty("rows").EnumerateArray()),
              row => row.GetProperty("entry").GetProperty("entry").GetProperty("entryId").GetGuid() == submission);
          return next;
        }
        baseline = next;
      }
    }
  }

  [Fact]
  public async Task V4CommandsAreStreamScopedAndSnapshotsReconnectWithoutReplaySupport() {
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
    Guid legacyWatch = await legacy.WatchAsync(session, TranscriptWatchTarget.Tail);
    Assert.Single(await legacy.BatchAsync("transcriptSnapshot", legacyWatch));

    Assert.Equal(HttpStatusCode.Forbidden, await first.SimpleWatchStatusAsync(1, session));
    using var opened = await RequestAsync(server.Client, HttpMethod.Post, $"/api/events/{first.Stream}",
        JsonContent.Create(new { open = new[] { session }, watched = Array.Empty<Guid>() }));
    Assert.Equal(HttpStatusCode.NoContent, opened.StatusCode);
    Assert.Equal(HttpStatusCode.Conflict, await first.SimpleWatchStatusAsync(1, session));
    Assert.Equal(HttpStatusCode.Conflict, await first.SimpleClearStatusAsync(1));
    using var legacyFlags = await RequestAsync(server.Client, HttpMethod.Post, $"/api/events/{first.Stream}/transcript",
        JsonContent.Create(new { version = 4, command = 2, session, requestId = Guid.NewGuid(),
          target = new { kind = "tail" }, knownBlocks = Array.Empty<object>() }));
    Assert.Equal(HttpStatusCode.BadRequest, legacyFlags.StatusCode);

    Guid firstWatch = Guid.NewGuid();
    Assert.Equal(HttpStatusCode.NoContent, await first.SimpleWatchStatusAsync(2, session, firstWatch));
    JsonElement firstSnapshot = Assert.Single(await first.BatchAsync("transcriptSnapshot", firstWatch, allowFormatting: true));
    Assert.False(firstSnapshot.TryGetProperty("support", out _));
    Guid firstEpoch = Cursor(firstSnapshot).Epoch;

    Guid secondWatch = Guid.NewGuid();
    using var secondOpen = await RequestAsync(server.Client, HttpMethod.Post, $"/api/events/{second.Stream}",
        JsonContent.Create(new { open = new[] { session }, watched = new[] { session }, transcript = new {
          version = 4, command = 1, requestId = secondWatch, session, target = new { kind = "fraction", fraction = 0.5 }
        } }));
    Assert.Equal(HttpStatusCode.NoContent, secondOpen.StatusCode);
    JsonElement secondSnapshot = Assert.Single(await second.BatchAsync("transcriptSnapshot", secondWatch, allowFormatting: true));
    Assert.NotEqual(firstEpoch, Cursor(secondSnapshot).Epoch);
    Assert.False(secondSnapshot.TryGetProperty("support", out _));

    Assert.Equal(HttpStatusCode.Conflict, await first.SimpleWatchStatusAsync(1, session, Guid.NewGuid(), alternateTarget: true));
    Assert.Equal(HttpStatusCode.Conflict, await first.SimpleWatchStatusAsync(2, session, Guid.NewGuid(), alternateTarget: true));
    Guid submission = Guid.NewGuid();
    using var sent = await RequestAsync(server.Client, HttpMethod.Post, $"/api/sessions/{session}/message-submissions",
        JsonContent.Create(new UserMessageSubmission(submission, 0, "v4 placement", TestLlmSelection.Default),
            options: TranscriptFrame.Json));
    Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
    long sequence = Cursor(firstSnapshot).Sequence;
    while (true) {
      var delta = Assert.Single(await first.BatchAsync("transcriptDelta", firstWatch, allowFormatting: true));
      Assert.Equal(firstEpoch, Cursor(delta).Epoch);
      Assert.Equal(sequence, delta.GetProperty("baseSequence").GetInt64());
      Assert.Equal(++sequence, Cursor(delta).Sequence);
      if (!delta.GetProperty("placedInputIds").EnumerateArray().Any(item => item.GetGuid() == submission))
        continue;
      Assert.Contains(delta.GetProperty("window").GetProperty("rows").EnumerateArray(),
          row => row.GetProperty("entry").GetProperty("entry").GetProperty("entryId").GetGuid() == submission);
      break;
    }
    Assert.Equal(HttpStatusCode.NoContent, await second.SimpleClearStatusAsync(2));
    Assert.Equal(HttpStatusCode.Conflict, await second.SimpleWatchStatusAsync(1, session));
    first.Dispose();
    using var reconnect = await Page.OpenAsync(server.Client);
    using var reconnectOpen = await RequestAsync(server.Client, HttpMethod.Post, $"/api/events/{reconnect.Stream}",
        JsonContent.Create(new { open = new[] { session }, watched = Array.Empty<Guid>() }));
    Assert.Equal(HttpStatusCode.NoContent, reconnectOpen.StatusCode);
    Guid freshWatch = Guid.NewGuid();
    Assert.Equal(HttpStatusCode.NoContent, await reconnect.SimpleWatchStatusAsync(1, session, freshWatch));
    JsonElement fresh = Assert.Single(await reconnect.BatchAsync("transcriptSnapshot", freshWatch, allowFormatting: true));
    Assert.NotEqual(firstEpoch, Cursor(fresh).Epoch);
    Assert.False(fresh.TryGetProperty("support", out _));
  }

  [Fact]
  public async Task DistantSeekReturnsBoundedPartsAndStaleRevisionCannotClaimSuccess() {
    using var database = new TemporaryDatabase();
    Guid session, placed, reply = Guid.NewGuid();
    using (var store = UrdStore.Open(database.Path)) {
      session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
      var run = TranscriptWorkFixture.Begin(store, session);
      Guid request = TranscriptWorkFixture.StartRequest(store, run);
      for (int index = 0; index < 75; index++)
        Assert.True(store.LlmResponses.Append(run, new(request, reply, index,
            $"## Part {index}\n\n{new string('x', 2900)}🙂\n\n", index == 74)));
      placed = Assert.Single(store.ReadTranscriptSyncPlacements(session, 0));
    }
    await using var server = new RunningServer(RunningServer.OptionsFor(database));
    await server.WaitForReadyAsync();
    using var page = await Page.OpenAsync(server.Client);
    var target = new TranscriptWatchTarget("fraction", Fraction: 0.4);
    Guid watch = await page.WatchAsync(session, target);
    var parts = await page.BatchAsync("transcriptSnapshot", watch);
    Assert.True(parts.Length > 1);
    var anchor = parts[0].GetProperty("anchor");
    Assert.Equal(reply, anchor.GetProperty("entry").GetProperty("entryId").GetGuid());
    Assert.Equal(placed, Assert.Single(parts[0].GetProperty("placedInputIds").EnumerateArray()).GetGuid());
    Assert.InRange(anchor.GetProperty("utf8Offset").GetInt32(), 80_000, 95_000);
    var blocks = parts.SelectMany(part => part.GetProperty("window").GetProperty("blocks").EnumerateArray()).ToArray();
    Assert.InRange(blocks.Length, 1, 24);
    Assert.Equal(blocks.Length, blocks.Select(block => block.GetProperty("id").GetString()).Distinct().Count());
    var known = blocks.Select(block => new TranscriptBlockVersion(block.GetProperty("id").GetString()!,
        block.GetProperty("contentStamp").GetString()!)).ToArray();
    known[0] = known[0] with { ContentStamp = "not-exact" };
    Guid cached = await page.WatchAsync(session, target, known: known);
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
    Guid neighbor = await page.WatchAsync(session, new("before", Cursor: before));
    var previous = await page.BatchAsync("transcriptSnapshot", neighbor);
    Assert.True(previous[0].GetProperty("anchor").GetProperty("utf8Offset").GetInt32() <=
        anchor.GetProperty("utf8Offset").GetInt32());

    Guid stale = await page.WatchAsync(session, new("anchor",
        new(Guid.NewGuid(), reply, TranscriptEntryKind.Text, 1), 0));
    var reset = await page.BatchAsync("transcriptReset", stale);
    Assert.Equal("targetUnavailable", reset[0].GetProperty("reason").GetString());
  }

  [Fact]
  public async Task ExactMiBMetadataUsesBoundedSseAndAnIndependentWatchScopedDownload() {
    using var database = new TemporaryDatabase();
    const int valueBytes = 1024 * 1024;
    const string origin = "https://example.test/";
    string destination = origin + new string('x', valueBytes - origin.Length);
    string markdown = $"[complete]({destination})\n\n" + string.Concat(Enumerable.Range(0, 32)
        .Select(i => $"## Part {i}\n\n{new string('z', 2900)}\n\n"));
    var (session, anchor) = await SeedExactAsync(database, markdown);
    await using var server = new RunningServer(RunningServer.OptionsFor(database));
    await server.WaitForReadyAsync();
    using var page = await Page.OpenAsync(server.Client);
    var target = new TranscriptWatchTarget("anchor", anchor.Entry, 0);
    Guid watch = await page.WatchAsync(session, target);
    JsonElement[] parts = await page.BatchAsync("transcriptSnapshot", watch);
    Assert.InRange(parts.Length, 2, 16);
    const string envelope = "event: transcriptSnapshot\ndata: \n\n";
    Assert.InRange(parts.Sum(part => Encoding.UTF8.GetByteCount(part.GetRawText()) + envelope.Length),
        1, 16 * TranscriptFrame.MaxBytes);
    JsonElement support = parts[0].GetProperty("support");
    Guid bundle = support.GetProperty("id").GetGuid();
    int wireLength = support.GetProperty("byteLength").GetInt32();
    Assert.NotEqual(Guid.Empty, bundle);
    Assert.Equal(valueBytes + 68, wireLength);
    Assert.All(parts, part => Assert.Equal(support.GetRawText(), part.GetProperty("support").GetRawText()));

    var blocks = parts.SelectMany(part => part.GetProperty("window").GetProperty("blocks").EnumerateArray()).ToArray();
    Assert.Equal(parts[0].GetProperty("window").GetProperty("blockCount").GetInt32(), blocks.Length);
    Assert.DoesNotContain(blocks, block => block.GetProperty("kind").GetString() == "markdownValue");
    var hosts = blocks.Where(block => block.GetProperty("kind").GetString() == "markdown")
        .Select(block => block.GetProperty("markdown")).ToArray();
    var replyHosts = hosts.Where(host => host.GetProperty("identity").GetProperty("entryId").GetGuid() == anchor.Entry.EntryId).ToArray();
    Assert.NotEmpty(replyHosts);
    Assert.Equal(Enumerable.Range(0, replyHosts.Length), replyHosts.Select(host => host.GetProperty("order").GetInt32()));
    var references = replyHosts.SelectMany(host => host.GetProperty("values").EnumerateArray()).ToArray();
    Assert.NotEmpty(references);
    Assert.All(references, value => {
      Assert.Equal("destination", value.GetProperty("kind").GetString());
      Assert.Equal("", value.GetProperty("text").GetString());
    });
    string? key = Assert.Single(references.Select(value => value.GetProperty("key").GetString()).Distinct());

    string path = SupportPath(page.Stream, watch, bundle);
    using var supported = await RequestAsync(server.Client, HttpMethod.Get, path);
    Assert.Equal(HttpStatusCode.OK, supported.StatusCode);
    AssertPrivateResponse(supported);
    Assert.Equal("application/octet-stream", supported.Content.Headers.ContentType?.ToString());
    Assert.Equal(wireLength, supported.Content.Headers.ContentLength);
    byte[] bytes = await supported.Content.ReadAsByteArrayAsync();
    Assert.Equal(wireLength, bytes.Length);
    string digest = Convert.ToHexString(SHA256.HashData(bytes.AsSpan(68)));
    Assert.Equal(key, digest);
    Assert.Equal(digest, Encoding.ASCII.GetString(bytes.AsSpan(0, 64)));
    Assert.Equal((uint)valueBytes, BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(64, 4)));
    Assert.Equal(destination, Encoding.UTF8.GetString(bytes.AsSpan(68)));

    using var peer = await Page.OpenAsync(server.Client);
    Guid peerWatch = await peer.WatchAsync(session, target);
    await peer.BatchAsync("transcriptSnapshot", peerWatch);
    using var outside = await RequestAsync(server.Client, HttpMethod.Get, SupportPath(peer.Stream, watch, bundle));
    Assert.Equal(HttpStatusCode.NotFound, outside.StatusCode);
    using var wrongWatch = await RequestAsync(server.Client, HttpMethod.Get, SupportPath(peer.Stream, peerWatch, bundle));
    Assert.Equal(HttpStatusCode.NotFound, wrongWatch.StatusCode);
    using var unknown = await RequestAsync(server.Client, HttpMethod.Get, SupportPath(page.Stream, watch, Guid.NewGuid()));
    Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    using var unmarked = await RequestAsync(server.Client, HttpMethod.Get, path, marker: false);
    Assert.Equal(HttpStatusCode.Forbidden, unmarked.StatusCode);
    await page.WatchAsync(session, target);
    using var superseded = await RequestAsync(server.Client, HttpMethod.Get, path);
    Assert.Equal(HttpStatusCode.NotFound, superseded.StatusCode);
  }

  private static string SupportPath(Guid stream, Guid watch, Guid bundle) => $"/api/events/{stream}/transcript/{watch}/support/{bundle}";

  private static async Task<(Guid Session, TranscriptSourceAnchor Anchor)> SeedExactAsync(TemporaryDatabase database, string markdown) {
    using var store = UrdStore.Open(database.Path);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    var run = TranscriptWorkFixture.Begin(store, session);
    Guid request = TranscriptWorkFixture.StartRequest(store, run), reply = Guid.NewGuid();
    const int size = 8 * 1024;
    for (int offset = 0; offset < markdown.Length; offset += size) {
      int end = Math.Min(offset + size, markdown.Length);
      Assert.True(store.LlmResponses.Append(run, new(request, reply, offset / size, markdown[offset..end], end == markdown.Length)));
    }
    var anchor = new TranscriptSourceAnchor(new(run.ExecutionId, reply, TranscriptEntryKind.Text, 0), 0);
    // Prime the real exact cache on all test OSes; the host below reads it from disk.
    await using var reader = store.OpenTranscriptProjection(exactRebuild: new FixtureRebuild(markdown));
    var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    reader.ExactCompleted += completion => {
      if (completion.SessionId == session) completed.TrySetResult();
    };
    Assert.IsType<TranscriptWindowResult.Deferred>(await reader.ReadWindowAsync(session, 0, anchor));
    await completed.Task.WaitAsync(TestAsync.TestTimeout);
    Assert.IsType<TranscriptWindowResult.Ready>(await reader.ReadWindowAsync(session, 0, anchor));
    return (session, anchor);
  }

  private sealed class FixtureRebuild(string markdown) : ITranscriptExactRebuild {
    public Task<TranscriptExactRebuildResult> RunAsync(MessageContentExtent extent, TranscriptMarkdownIdentity identity,
        Action<TranscriptMarkdownBlock, byte[]> acceptUnpublished, CancellationToken cancellation) {
      foreach (var block in TranscriptMarkdownFormatter.FormatRebuild(markdown, identity, true, cancellation))
        acceptUnpublished(block, TranscriptMarkdownFormatter.Encode(block));
      return Task.FromResult(TranscriptExactRebuildResult.Succeeded);
    }
  }

  private static TranscriptResumeCursor Cursor(JsonElement frame) => new(frame.GetProperty("epoch").GetGuid(),
      frame.GetProperty("historyRevision").GetInt64(), frame.GetProperty("sequence").GetInt64());

  private sealed class Page(HttpClient client, HttpResponseMessage response, StreamReader reader) : IDisposable {
    internal Guid Stream { get; private set; }

    internal static async Task<Page> OpenAsync(HttpClient client) {
      var response = await RequestAsync(client, HttpMethod.Get, "/api/events", completionOption: HttpCompletionOption.ResponseHeadersRead);
      var page = new Page(client, response, new(await response.Content.ReadAsStreamAsync()));
      try {
        var connected = await page.EventAsync();
        Assert.Equal("connected", connected.Name);
        page.Stream = connected.Data.GetProperty("stream").GetGuid();
        return page;
      } catch {
        page.Dispose();
        throw;
      }
    }

    internal async Task<Guid> WatchAsync(Guid session, TranscriptWatchTarget target, TranscriptResumeCursor? resume = null,
        TranscriptBlockVersion[]? known = null) {
      var request = new TranscriptWatchRequest(TranscriptWatchRequest.CurrentVersion, session, Guid.NewGuid(), target, resume, known);
      using var registered = await RequestAsync(client, HttpMethod.Post, $"/api/events/{Stream}/transcript",
          JsonContent.Create(request, options: TranscriptFrame.Json));
      Assert.Equal(HttpStatusCode.NoContent, registered.StatusCode);
      return request.RequestId;
    }

    internal async Task<HttpStatusCode> SimpleWatchStatusAsync(long command, Guid session, Guid? requestId = null,
        bool alternateTarget = false) {
      object target = alternateTarget ? new { kind = "fraction", fraction = 0.5 } : new { kind = "tail" };
      using var result = await RequestAsync(client, HttpMethod.Post, $"/api/events/{Stream}/transcript",
          JsonContent.Create(new { version = 4, command, session, requestId = requestId ?? Guid.NewGuid(), target }));
      return result.StatusCode;
    }

    internal async Task<HttpStatusCode> SimpleClearStatusAsync(long command) {
      using var result = await RequestAsync(client, HttpMethod.Post, $"/api/events/{Stream}/transcript",
          JsonContent.Create(new { version = 4, command }));
      return result.StatusCode;
    }

    internal async Task<JsonElement[]> BatchAsync(string expected, Guid request, bool allowFormatting = false) {
      var parts = new List<JsonElement>();
      do {
        var (name, frame) = await EventAsync();
        if (!frame.TryGetProperty("requestId", out JsonElement id) || id.GetGuid() != request)
          continue;
        if (allowFormatting && name == "transcriptProjection") {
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
