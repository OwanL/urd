using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Urd.Backend.Tests.Support;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Server;
using Xunit;
using static Urd.Backend.Tests.Support.ScriptedResponses;
using static Urd.Backend.Tests.Support.TestAsync;
using static Urd.Backend.Tests.Support.HttpTest;

namespace Urd.Backend.Tests.Hosting;

public sealed class SessionEventRoutesTests {
  private static readonly JsonSerializerOptions json = new(JsonSerializerDefaults.Web) {
    Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
  };

  [Fact]
  public async Task StreamAnnouncesCreationAndRegistrationWithoutReconnect() {
    using var database = new TemporaryDatabase();
    await using var server = new RunningServer(RunningServer.OptionsFor(database));
    await server.WaitForReadyAsync();

    using HttpResponseMessage stream = await OpenStreamAsync(server.Client);
    Assert.Equal("text/event-stream", stream.Content.Headers.ContentType?.MediaType);
    AssertPrivateResponse(stream);
    Assert.Empty(stream.Content.Headers.ContentEncoding);
    Assert.Equal("no", stream.Headers.GetValues("X-Accel-Buffering").Single());
    using var reader = new StreamReader(await stream.Content.ReadAsStreamAsync());

    JsonElement connected = await ReadEventAsync(reader, "connected");
    Guid streamId = connected.GetProperty("stream").GetGuid();
    Assert.NotEqual(Guid.Empty, connected.GetProperty("boot").GetGuid());
    Assert.True(connected.GetProperty("rowSplices").GetBoolean());
    Assert.True(connected.GetProperty("providerHealthHints").GetBoolean());

    using HttpResponseMessage created = await RequestAsync(server.Client, HttpMethod.Post, "/api/sessions", JsonBody("{}"));
    Assert.Equal(HttpStatusCode.Created, created.StatusCode);
    Guid sessionId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionId").GetGuid();
    JsonElement announced = await ReadEventAsync(reader, "session-created");
    Assert.Equal(sessionId, announced.GetProperty("session").GetGuid());
    Assert.Single(announced.EnumerateObject());
    await ReadEventAsync(reader, "workspace-tabs-changed");
    Assert.Empty((await ReadEventAsync(reader, "sessions-changed")).EnumerateObject());
    using HttpResponseMessage pinned = await RequestAsync(server.Client, HttpMethod.Post, "/api/workspace/tabs",
        JsonBody($"{{\"revision\":0,\"sessionId\":\"{sessionId:D}\",\"pinned\":true}}"));
    Assert.Equal(HttpStatusCode.OK, pinned.StatusCode);
    await ReadEventAsync(reader, "workspace-tabs-changed");

    // The next frames must be registration state, not a session list invalidation for a pin.
    Guid missingId = Guid.NewGuid();
    using HttpResponseMessage registered = await UpdateAsync(server.Client, streamId,
        [missingId, sessionId], [missingId, sessionId]);
    Assert.Equal(HttpStatusCode.NoContent, registered.StatusCode);
    var handshake = new (string Name, JsonElement Data)[5];
    for (int index = 0; index < handshake.Length; index++)
      handshake[index] = await ReadEventAsync(reader);
    Assert.Equal(2, handshake.Count(frame => frame.Name == "browser"));
    Assert.Contains(handshake, frame => frame.Name == "browser" && frame.Data.GetProperty("session").GetGuid() == sessionId);
    JsonElement missing = Assert.Single(handshake, frame => frame.Name == "status"
        && frame.Data.GetProperty("session").GetGuid() == missingId).Data;
    Assert.Equal("unavailable", missing.GetProperty("status").GetString());
    JsonElement status = Assert.Single(handshake, frame => frame.Name == "status"
        && frame.Data.GetProperty("session").GetGuid() == sessionId).Data;
    Assert.Equal("idle", status.GetProperty("status").GetString());
    Assert.Equal(connected.GetProperty("boot").GetGuid(), status.GetProperty("boot").GetGuid());
    JsonElement change = Assert.Single(handshake, frame => frame.Name == "change").Data;
    Assert.Equal(sessionId, change.GetProperty("session").GetGuid());
    Assert.Equal(status.GetProperty("version").GetInt64(), change.GetProperty("version").GetInt64());

    using HttpResponseMessage unwatched = await UpdateAsync(server.Client, streamId, [sessionId], []);
    Assert.Equal(HttpStatusCode.NoContent, unwatched.StatusCode);
    Assert.Equal(sessionId, (await ReadEventAsync(reader, "browser")).GetProperty("session").GetGuid());
    Assert.Equal("idle", (await ReadEventAsync(reader, "status")).GetProperty("status").GetString());

    string closePath = $"/api/sessions/{sessionId}/close";
    using HttpResponseMessage closed = await RequestAsync(server.Client, HttpMethod.Post, closePath, JsonBody("{}"));
    Assert.Equal(HttpStatusCode.NoContent, closed.StatusCode);
    Assert.Equal("1", closed.Headers.GetValues("X-Urd-Closed-Today").Single());
    Assert.True(DateOnly.TryParseExact(closed.Headers.GetValues("X-Urd-Closed-Day").Single(), "yyyy-MM-dd",
        System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _));
    Assert.Empty(await closed.Content.ReadAsByteArrayAsync());
    Assert.Equal("unavailable", (await ReadEventAsync(reader, "status")).GetProperty("status").GetString());
    await ReadEventAsync(reader, "workspace-tabs-changed");
    Assert.Empty((await ReadEventAsync(reader, "sessions-changed")).EnumerateObject());
    using HttpResponseMessage listed = await RequestAsync(server.Client, HttpMethod.Get, "/api/sessions");
    Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
    Assert.Empty((await listed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionIds").EnumerateArray());

    using HttpResponseMessage alreadyClosed = await RequestAsync(server.Client, HttpMethod.Post, closePath, JsonBody("{}"));
    Assert.Equal(HttpStatusCode.NotFound, alreadyClosed.StatusCode);
    Assert.False(alreadyClosed.Headers.Contains("X-Urd-Closed-Today"));
    await AssertNoEventAsync(reader, TimeSpan.FromMilliseconds(200));

    stream.Dispose();
    using HttpResponseMessage stale = await WaitForDisconnectedAsync(server.Client, streamId, sessionId);
    Assert.Equal(HttpStatusCode.NotFound, stale.StatusCode);
  }

  [Fact]
  public async Task CoalescedTailExtentRetainsStructuralRemovalAndQuestionWatermarks() {
    using var database = new TemporaryDatabase();
    using var store = TestStore.Open(database);
    await using var sessions = new SessionManager(store, _ => throw new InvalidOperationException("No model request."));
    PrimarySession session = await sessions.CreatePrimaryAsync();
    using var page = new SessionEventPage(sessions.BootId, _ => { });
    using var deadline = new CancellationTokenSource(TestTimeout);
    await page.UpdateAsync(sessions, [session.Id], [session.Id], deadline.Token);
    Assert.Equal("browser", (await page.ReadNextAsync(deadline.Token)).Event?.Name);
    Assert.Equal("status", (await page.ReadNextAsync(deadline.Token)).Event?.Name);
    Assert.Equal("change", (await page.ReadNextAsync(deadline.Token)).Event?.Name);

    var extent = new TranscriptTailExtent(Guid.NewGuid(), Guid.NewGuid(), 0, 2, 400);
    await session.ReadUnderLockAsync(() => {
      session.PublishChange(questionsChanged: true);
      session.PublishChange(transcriptRemoved: true);
      session.PublishChange(tailExtent: extent);
      session.PublishChange(tailExtent: extent with { ThroughSegment = 3, Weight = 500 });
      return true;
    });
    var change = Assert.IsType<SessionSseEvent>((await page.ReadNextAsync(deadline.Token)).Event);
    Assert.Equal("change", change.Name);
    JsonElement data = JsonSerializer.SerializeToElement(change.Data, json);
    Assert.Equal(4, data.GetProperty("version").GetInt64());
    Assert.Equal(2, data.GetProperty("structureVersion").GetInt64());
    Assert.Equal(2, data.GetProperty("snapshotVersion").GetInt64());
    Assert.Equal(1, data.GetProperty("questionsVersion").GetInt64());
    Assert.Equal(2, data.GetProperty("transcriptRemovalVersion").GetInt64());
    Assert.Equal(3, data.GetProperty("tailExtent").GetProperty("throughSegment").GetInt64());
    Assert.Equal(500, data.GetProperty("tailExtent").GetProperty("weight").GetInt64());

    using var reconnected = new SessionEventPage(sessions.BootId, _ => { });
    await reconnected.UpdateAsync(sessions, [session.Id], [session.Id], deadline.Token);
    await reconnected.ReadNextAsync(deadline.Token);
    await reconnected.ReadNextAsync(deadline.Token);
    var replay = Assert.IsType<SessionSseEvent>((await reconnected.ReadNextAsync(deadline.Token)).Event);
    JsonElement replayData = JsonSerializer.SerializeToElement(replay.Data, json);
    Assert.Equal(2, replayData.GetProperty("transcriptRemovalVersion").GetInt64());
    Assert.Equal(2, replayData.GetProperty("snapshotVersion").GetInt64());
  }

  [Fact]
  public async Task WatchedSessionIgnoresOversizedToolProgressAndKeepsSubsequentChanges() {
    using var database = new TemporaryDatabase();
    using var store = TestStore.Open(database);
    await using var sessions = new SessionManager(store, _ => throw new InvalidOperationException("No model request."));
    PrimarySession session = await sessions.CreatePrimaryAsync();
    using var page = new SessionEventPage(sessions.BootId, _ => { });
    using var deadline = new CancellationTokenSource(TestTimeout);
    await page.UpdateAsync(sessions, [session.Id], [session.Id], deadline.Token);
    Assert.Equal("browser", (await page.ReadNextAsync(deadline.Token)).Event?.Name);
    Assert.Equal("status", (await page.ReadNextAsync(deadline.Token)).Event?.Name);
    Assert.Equal("change", (await page.ReadNextAsync(deadline.Token)).Event?.Name);

    string oversized = new('x', 1024 * 1024);
    await session.ReadUnderLockAsync(() => {
      // Neither an oversized update nor a burst of small updates belongs in the page queue.
      session.PublishToolProgress(new(Guid.NewGuid(), Guid.NewGuid(), "call", oversized));
      for (int index = 0; index < 1000; index++)
        session.PublishToolProgress(new(Guid.NewGuid(), Guid.NewGuid(), "call", "running"));
      session.PublishToolProgress(new(Guid.NewGuid(), Guid.NewGuid(), "call", oversized));
      session.PublishChange(questionsChanged: true);
      return true;
    });

    SessionSseRead next = await page.ReadNextAsync(deadline.Token);
    Assert.False(page.IsClosed);
    Assert.Equal("change", next.Event?.Name);
    JsonElement data = JsonSerializer.SerializeToElement(next.Event!.Data, json);
    Assert.Equal(1, data.GetProperty("questionsVersion").GetInt64());
  }

  [Fact]
  public async Task OpenTabGetsQuestionChangesWhileItsTranscriptIsNotWatched() {
    using var database = new TemporaryDatabase();
    using var store = TestStore.Open(database);
    await using var sessions = new SessionManager(store, _ => throw new InvalidOperationException("No model request."));
    PrimarySession root = await sessions.CreatePrimaryAsync();
    using var page = new SessionEventPage(sessions.BootId, _ => { });
    using var deadline = new CancellationTokenSource(TestTimeout);
    await page.UpdateAsync(sessions, [root.Id], [], deadline.Token);
    Assert.Equal("browser", (await page.ReadNextAsync(deadline.Token)).Event?.Name);
    Assert.Equal(0, await ReadQuestionsVersion(false));

    Task<string> first = root.AskUserAsync("First question", null, [], false, deadline.Token);
    long firstVersion = await ReadQuestionsVersion(true);
    Task<string> second = root.AskUserAsync("Second question", null, [], false, deadline.Token);
    Assert.True(await ReadQuestionsVersion(true) > firstVersion);

    foreach (PendingUserQuestion question in await root.ReadUserQuestionsAsync(deadline.Token))
      Assert.True(await root.AnswerUserQuestionAsync(question.Id, "answer", deadline.Token));
    Assert.Equal("answer", await first);
    Assert.Equal("answer", await second);

    async Task<long> ReadQuestionsVersion(bool pending) {
      var message = (await page.ReadNextAsync(deadline.Token)).Event;
      Assert.Equal("status", message?.Name);
      JsonElement data = JsonSerializer.SerializeToElement(message!.Data, json);
      Assert.Equal(pending, data.GetProperty("hasPendingUserQuestion").GetBoolean());
      return data.GetProperty("questionsVersion").GetInt64();
    }
  }

  [Fact]
  public async Task WatchedSessionReplaysLatestToolDraft() {
    using var database = new TemporaryDatabase();
    using var store = TestStore.Open(database);
    using var client = new ScriptedChatClient(Complete);
    await using var sessions = new SessionManager(store, _ => client, [], Path.GetDirectoryName(database.Path)!);
    PrimarySession session = await sessions.CreatePrimaryAsync();
    Guid executionId = Guid.NewGuid();
    Guid requestId = Guid.NewGuid();
    using var drafts = new Urd.Core.Execution.ToolDraftBuffer(executionId, requestId, session.ToolDraftGate,
        session.PublishToolDraft);
    string Emoji(int count) => string.Concat(Enumerable.Repeat("😀", count));
    string arguments = "[" + Emoji(1100);
    drafts.Append(0, "call", "read", System.Text.Encoding.UTF8.GetBytes(arguments));
    drafts.Complete(0, null, null, System.Text.Encoding.UTF8.GetBytes(arguments + "]"));

    using var page = new SessionEventPage(sessions.BootId, _ => { });
    await page.UpdateAsync(sessions, [session.Id], [session.Id], CancellationToken.None);
    using var deadline = new CancellationTokenSource(TestTimeout);
    SessionSseEvent? replay;
    do replay = (await page.ReadNextAsync(deadline.Token)).Event; while (replay?.Name != "tool-draft");
    using JsonDocument document = JsonDocument.Parse(JsonSerializer.Serialize(replay.Data));
    JsonElement data = document.RootElement;
    Assert.Equal(session.Id, data.GetProperty("session").GetGuid());
    Assert.Equal(sessions.BootId, data.GetProperty("boot").GetGuid());
    Assert.Equal(executionId, data.GetProperty("executionId").GetGuid());
    Assert.Equal(requestId, data.GetProperty("requestId").GetGuid());
    Assert.Equal("drafted", data.GetProperty("state").GetString());
    Assert.Equal(4402, data.GetProperty("argumentBytes").GetInt64());
    Assert.Equal("[" + Emoji(255), data.GetProperty("head").GetString());
    Assert.Equal(Emoji(767) + "]", data.GetProperty("tail").GetString());
  }

  [Fact]
  public async Task WorkingMetricsPushMatchesTheLiveSnapshotWithoutATranscriptWatch() {
    using var database = new TemporaryDatabase();
    var waiting = Signal();
    var release = Signal();
    await using var server = new RunningServer(RunningServer.OptionsForIsolatedWorkspace(database),
        createClient: () => new ScriptedChatClient(token => Paused(waiting, release, token)));
    await server.WaitForReadyAsync();
    using HttpResponseMessage created = await RequestAsync(server.Client, HttpMethod.Post, "/api/sessions", JsonBody("{}"));
    Guid session = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionId").GetGuid();
    using HttpResponseMessage stream = await OpenStreamAsync(server.Client);
    using var reader = new StreamReader(await stream.Content.ReadAsStreamAsync());
    JsonElement connected = await ReadEventAsync(reader, "connected");
    Guid streamId = connected.GetProperty("stream").GetGuid();
    Guid[] open = [session];
    using HttpResponseMessage registered = await UpdateAsync(server.Client, streamId,
        JsonSerializer.Serialize(new { open, watched = Array.Empty<Guid>(), metrics = open }, json));
    Assert.Equal(HttpStatusCode.NoContent, registered.StatusCode);
    await ReadEventAsync(reader, "browser");
    Assert.Equal("idle", (await ReadEventAsync(reader, "status")).GetProperty("status").GetString());

    try {
      var submission = new UserMessageSubmission(Guid.NewGuid(), 0, "start", TestLlmSelection.Default with { ContextWindow = 100_000 });
      using HttpResponseMessage started = await RequestAsync(server.Client, HttpMethod.Post,
          $"/api/sessions/{session}/message-submissions", JsonContent.Create(submission, options: json));
      Assert.Equal(HttpStatusCode.OK, started.StatusCode);
      var receipt = Assert.IsType<UserMessageReceipt>(await started.Content.ReadFromJsonAsync<UserMessageReceipt>(json));
      Assert.True(receipt.Acceptance == MessageAcceptance.Accepted, $"Fixture input was refused: {receipt.RefusalReason}.");
      await waiting.Task.WaitAsync(TestTimeout);
      Assert.Equal("running", (await ReadEventAsync(reader, "status")).GetProperty("status").GetString());
      JsonElement pushed = await ReadMetricsAsync();
      Assert.Equal(session, pushed.GetProperty("session").GetGuid());
      Assert.Equal(connected.GetProperty("boot").GetGuid(), pushed.GetProperty("boot").GetGuid());
      Assert.False(pushed.GetProperty("snapshotFailed").GetBoolean());
      Assert.False(pushed.GetProperty("usageFailed").GetBoolean());
      Assert.Equal(2, pushed.GetProperty("usage").EnumerateObject().Count());
      Assert.Equal(100_000, pushed.GetProperty("metrics").GetProperty("contextWindow").GetInt32());
      // Re-register after the provider entered its wait to compare a fully settled phase anchor.
      using HttpResponseMessage replay = await UpdateAsync(server.Client, streamId,
          JsonSerializer.Serialize(new { open, watched = Array.Empty<Guid>(), metrics = open }, json));
      Assert.Equal(HttpStatusCode.NoContent, replay.StatusCode);
      using HttpResponseMessage snapshot = await RequestAsync(server.Client, HttpMethod.Get, $"/api/sessions/{session}/snapshot");
      JsonElement full = await snapshot.Content.ReadFromJsonAsync<JsonElement>();
      while (!Compare(CompareTime(pushed), full.GetProperty("workingTime")))
        pushed = await ReadMetricsAsync();
      Assert.True(JsonElement.DeepEquals(full.GetProperty("contextUsage"), pushed.GetProperty("metrics").GetProperty("contextUsage")));
    } finally {
      release.TrySetResult();
    }

    async Task<JsonElement> ReadMetricsAsync() {
      while (true) {
        var (name, data) = await ReadEventAsync(reader);
        if (name == "session-metrics")
          return data;
        Assert.Equal("status", name);
      }
    }

    static JsonElement CompareTime(JsonElement notice) => notice.GetProperty("metrics").GetProperty("workingTime");
    static bool Compare(JsonElement metrics, JsonElement full) =>
        metrics.EnumerateObject().All(value => JsonElement.DeepEquals(value.Value, full.GetProperty(value.Name)));
  }

  [Fact]
  public async Task EventRoutesKeepTheBrowserGateAndBoundRegistrationSets() {
    using var database = new TemporaryDatabase();
    await using var server = new RunningServer(RunningServer.OptionsFor(database));
    await server.WaitForReadyAsync();

    using (HttpResponseMessage denied = await RequestAsync(server.Client, HttpMethod.Get, "/api/events", marker: false)) {
      Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
      AssertPrivateResponse(denied);
    }
    using (HttpResponseMessage denied = await RequestAsync(server.Client, HttpMethod.Post,
        $"/api/events/{Guid.NewGuid()}", JsonBody("{\"open\":[],\"watched\":[]}"), marker: false)) {
      Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
      AssertPrivateResponse(denied);
    }

    using HttpResponseMessage stream = await OpenStreamAsync(server.Client);
    using var reader = new StreamReader(await stream.Content.ReadAsStreamAsync());
    Guid streamId = (await ReadEventAsync(reader, "connected")).GetProperty("stream").GetGuid();
    string tooMany = JsonSerializer.Serialize(new {
      open = Enumerable.Range(1, SessionEventQueue.MaxOpenSessions + 1).Select(_ => Guid.NewGuid()).ToArray(),
      watched = Array.Empty<Guid>()
    }, json);
    using HttpResponseMessage rejected = await UpdateAsync(server.Client, streamId, tooMany);
    Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
    AssertPrivateResponse(rejected);

    Guid id = Guid.NewGuid();
    foreach (var invalid in new[] {
      new { open = Array.Empty<Guid>(), watched = Array.Empty<Guid>(), metrics = new[] { id } },
      new { open = new[] { id }, watched = new[] { id }, metrics = new[] { id } },
      new { open = new[] { id }, watched = Array.Empty<Guid>(), metrics = new[] { id, id } }
    }) {
      using HttpResponseMessage invalidMetrics = await UpdateAsync(server.Client, streamId, JsonSerializer.Serialize(invalid, json));
      Assert.Equal(HttpStatusCode.BadRequest, invalidMetrics.StatusCode);
    }
  }

  private static Task<HttpResponseMessage> OpenStreamAsync(HttpClient client) =>
      RequestAsync(client, HttpMethod.Get, "/api/events", completionOption: HttpCompletionOption.ResponseHeadersRead);

  private static async Task<HttpResponseMessage> WaitForDisconnectedAsync(HttpClient client, Guid streamId, Guid sessionId) {
    using var deadline = new CancellationTokenSource(TestAsync.TestTimeout);
    while (true) {
      HttpResponseMessage response = await UpdateAsync(client, streamId, [sessionId], []);
      if (response.StatusCode == HttpStatusCode.NotFound)
        return response;
      response.Dispose();
      await Task.Delay(10, deadline.Token);
    }
  }

  private static Task<HttpResponseMessage> UpdateAsync(HttpClient client, Guid streamId, Guid[] open, Guid[] watched) =>
      UpdateAsync(client, streamId, JsonSerializer.Serialize(new { open, watched }, json));

  private static Task<HttpResponseMessage> UpdateAsync(HttpClient client, Guid streamId, string jsonBody) =>
      RequestAsync(client, HttpMethod.Post, $"/api/events/{streamId}", JsonBody(jsonBody));

  private static async Task<JsonElement> ReadEventAsync(StreamReader reader, string expectedName) {
    (string name, JsonElement data) = await ReadEventAsync(reader);
    Assert.Equal(expectedName, name);
    return data;
  }

  private static async Task<(string Name, JsonElement Data)> ReadEventAsync(StreamReader reader) {
    string name = await ReadEventNameAsync(reader);
    string? data = null;
    while (true) {
      string? line = await reader.ReadLineAsync().WaitAsync(TestAsync.TestTimeout);
      Assert.NotNull(line);
      if (line.Length == 0)
        break;
      if (line.StartsWith("data: ", StringComparison.Ordinal))
        data = line[6..];
    }
    Assert.NotNull(data);
    using JsonDocument document = JsonDocument.Parse(data);
    return (name, document.RootElement.Clone());
  }

  private static async Task<string> ReadEventNameAsync(StreamReader reader) {
    while (true) {
      string? line = await reader.ReadLineAsync().WaitAsync(TestAsync.TestTimeout);
      Assert.NotNull(line);
      if (line.StartsWith("event: ", StringComparison.Ordinal))
        return line[7..];
    }
  }

  private static async Task AssertNoEventAsync(StreamReader reader, TimeSpan duration) {
    using var cancellation = new CancellationTokenSource(duration);
    await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await reader.ReadLineAsync(cancellation.Token));
  }
}
