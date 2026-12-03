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

    internal async Task<JsonElement[]> BatchAsync(string expected, Guid request) {
      var parts = new List<JsonElement>();
      do {
        var (name, frame) = await EventAsync();
        if (!frame.TryGetProperty("requestId", out JsonElement id) || id.GetGuid() != request)
          continue;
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
