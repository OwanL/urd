using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Xunit;
using static Urd.Backend.Tests.Support.ScriptedResponses;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Hosting;

// Real HTTP admission must not transfer execution ownership to a connection or bypass host drain.
public sealed class SessionHttpLifetimeTests {
  private static readonly JsonSerializerOptions json = new(JsonSerializerDefaults.Web) {
    Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
  };

  [Fact]
  public async Task PreparedFirstSendPromotesAfterAcceptanceAndSurvivesLostAcknowledgementWithoutReplay() {
    var entered = Signal();
    var finish = Signal();
    CancellationToken llmCancellation = default;
    var client = new ScriptedChatClient(token => {
      llmCancellation = token;
      return Paused(entered, finish, token);
    });
    var database = new TemporaryDatabase();
    var server = new RunningServer(RunningServer.OptionsForIsolatedWorkspace(database),
        createClient: () => client);
    try {
      Uri origin = await server.WaitForReadyAsync();
      server.Client.DefaultRequestHeaders.Add("X-Urd-Client", "browser");
      using HttpResponseMessage stream = await server.Client.GetAsync("/api/events", HttpCompletionOption.ResponseHeadersRead);
      using var reader = new StreamReader(await stream.Content.ReadAsStreamAsync());
      await ReadEventAsync(reader, "connected");
      Guid sessionId = Guid.NewGuid();
      string preparation = $"/api/sessions/{sessionId}/preparation";
      using HttpResponseMessage prepared = await server.Client.PutAsJsonAsync(preparation,
          new { workingDirectory = (string?)null, connectionIds = Array.Empty<Guid>() });
      Assert.Equal(HttpStatusCode.OK, prepared.StatusCode);
      Assert.Equal("prepared", (await prepared.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());

      var refused = new UserMessageSubmission(Guid.NewGuid(), 1, "test stale revision", TestLlmSelection.Default);
      using HttpResponseMessage stale = await server.Client.PostAsJsonAsync($"/api/sessions/{sessionId}/message-submissions", refused, json);
      Assert.Equal(MessageRefusalReason.StaleRevision, (await stale.Content.ReadFromJsonAsync<UserMessageReceipt>(json))!.RefusalReason);
      Assert.Equal(0, client.Calls);

      // Neither preparation nor refusal emits a discovery event. Legacy creation is still visible.
      Guid legacy = await CreateSessionAsync(server.Client);
      Assert.Equal(legacy, (await ReadEventAsync(reader, "session-created")).GetProperty("session").GetGuid());
      await ReadEventAsync(reader, "workspace-tabs-changed");
      Assert.Empty((await ReadEventAsync(reader, "sessions-changed")).EnumerateObject());
      await AssertVisibleAsync(server.Client, [legacy], [legacy]);

      var submission = new UserMessageSubmission(Guid.NewGuid(), 0, "survives a disconnected sender", TestLlmSelection.Default);
      await SendWithoutReadingAcknowledgementAsync(origin, sessionId, submission, entered.Task);
      Assert.Equal(sessionId, (await ReadEventAsync(reader, "session-created")).GetProperty("session").GetGuid());
      await ReadEventAsync(reader, "workspace-tabs-changed");
      Assert.Empty((await ReadEventAsync(reader, "sessions-changed")).EnumerateObject());
      Assert.Equal("visible", (await server.Client.GetFromJsonAsync<JsonElement>(preparation)).GetProperty("status").GetString());
      await AssertVisibleAsync(server.Client, [sessionId, legacy], [legacy, sessionId]);

      UserMessageReceipt receipt = (await server.Client.GetFromJsonAsync<UserMessageReceipt>(
          $"/api/sessions/{sessionId}/message-submissions/{submission.SubmissionId}", json))!;
      Assert.Equal(MessageAcceptance.Accepted, receipt.Acceptance);
      Assert.Equal(submission, receipt.Submission);
      Assert.False(llmCancellation.IsCancellationRequested);
      using HttpResponseMessage retry = await server.Client.PostAsJsonAsync(
          $"/api/sessions/{sessionId}/message-submissions", submission, json);
      Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
      Assert.Equal(receipt, await retry.Content.ReadFromJsonAsync<UserMessageReceipt>(json));
      Assert.Equal(1, client.Calls);
      Assert.Null(Assert.Single(StoredExecutions.Read(database)).Outcome);
      using (var quiet = new CancellationTokenSource(TimeSpan.FromMilliseconds(200)))
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await reader.ReadLineAsync(quiet.Token));

      finish.TrySetResult();
      SessionSnapshot settled = await WaitForSettlementAsync(server.Client, sessionId, receipt.ExecutionId!.Value);
      Assert.Equal(ExecutionOutcome.Completed, settled.LastSettlement!.Outcome);
      Assert.Equal("visible", StoredLlmResponses.ReadText(database));
      Assert.Equal(submission.SubmissionId, Assert.Single(StoredSubmissions.Read(database), input => input.ExecutionId is not null).SubmissionId);
      Assert.Single(StoredExecutions.ReadRequests(database));
      Assert.Equal(1, client.Calls);
    } finally {
      finish.TrySetResult();
      await server.DisposeAsync();
      database.Dispose();
    }

    Assert.Equal(1, client.DisposeCalls);
  }

  [Fact]
  public async Task HostStopFencesHttpAndRetainsLeaseAndClientUntilAdmittedLlmCleanupFinishes() {
    var entered = Signal();
    var cleanupEntered = Signal();
    var releaseCleanup = Signal();
    async IAsyncEnumerable<ChatResponseUpdate> Response([EnumeratorCancellation] CancellationToken token) {
      try {
        yield return Text("started");
        entered.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
      } finally {
        cleanupEntered.TrySetResult();
        await releaseCleanup.Task;
      }
    }

    var client = new ScriptedChatClient(token => Response(token));
    var database = new TemporaryDatabase();
    string dataRoot = Path.GetDirectoryName(database.Path)!;
    var server = new RunningServer(RunningServer.OptionsForIsolatedWorkspace(database), createClient: () => client);
    try {
      await server.WaitForReadyAsync();
      server.Client.DefaultRequestHeaders.Add("X-Urd-Client", "browser");
      Guid sessionId = await CreateSessionAsync(server.Client);
      var submission = new UserMessageSubmission(Guid.NewGuid(), 0, "stop after HTTP admission", TestLlmSelection.Default);
      using HttpResponseMessage sent = await server.Client.PostAsJsonAsync(
          $"/api/sessions/{sessionId}/message-submissions", submission, json);
      Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
      UserMessageReceipt receipt = (await sent.Content.ReadFromJsonAsync<UserMessageReceipt>(json))!;
      Assert.Equal(MessageAcceptance.Accepted, receipt.Acceptance);
      await entered.Task.WaitAsync(TestTimeout);

      server.Cancel();
      Task stopped = server.WaitForCompletionAsync();
      await cleanupEntered.Task.WaitAsync(TestTimeout);
      Assert.False(stopped.IsCompleted);
      Assert.Equal(0, client.DisposeCalls);
      Assert.Throws<IOException>(() => {
        using var lease = new FileStream(Path.Combine(dataRoot, "urd.lock"),
            FileMode.Open, FileAccess.ReadWrite, FileShare.None);
      });
      StoredExecution pending = Assert.Single(StoredExecutions.Read(database));
      Assert.False(pending.Stopping);
      Assert.Null(pending.Outcome);
      await AssertCreationBlockedAsync(server.Client);
      Assert.Single(StoredSessions.Read(database));
      Assert.Single(StoredSubmissions.Read(database));
      Assert.False(stopped.IsCompleted);

      releaseCleanup.TrySetResult();
      await stopped;
      Assert.Equal(1, client.DisposeCalls);
      Assert.Null(Assert.Single(StoredExecutions.Read(database)).Outcome);
      using (UrdStore reopened = UrdStore.Open(database.Path))
        Assert.Equal(new SessionPause(PauseReason.Interrupted, null, null, 1),
            Assert.Single(reopened.Pauses.ReadNotices(sessionId)));
      using (var releasedLease = new FileStream(Path.Combine(dataRoot, "urd.lock"),
          FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        Assert.True(releasedLease.CanWrite);

      await using var restarted = new RunningServer(RunningServer.OptionsFor(database));
      await restarted.WaitForReadyAsync();
      restarted.Client.DefaultRequestHeaders.Add("X-Urd-Client", "browser");
      JsonElement snapshot = await restarted.Client.GetFromJsonAsync<JsonElement>($"/api/sessions/{sessionId}/snapshot");
      Assert.Equal(receipt.ExecutionId!.Value, snapshot.GetProperty("unsettledExecutionId").GetGuid());
      Assert.False(snapshot.GetProperty("stopRequested").GetBoolean());
      Assert.Equal("endPaused", snapshot.GetProperty("stopAction").GetString());
      AssertInterruptedPause(snapshot.GetProperty("pauses"));

      using HttpResponseMessage stream = await restarted.Client.GetAsync("/api/events", HttpCompletionOption.ResponseHeadersRead);
      Assert.Equal(HttpStatusCode.OK, stream.StatusCode);
      using var reader = new StreamReader(await stream.Content.ReadAsStreamAsync());
      Guid streamId = (await ReadEventAsync(reader, "connected")).GetProperty("stream").GetGuid();
      using HttpResponseMessage registration = await restarted.Client.PostAsJsonAsync($"/api/events/{streamId}",
          new { open = new[] { sessionId }, watched = Array.Empty<Guid>() });
      Assert.Equal(HttpStatusCode.NoContent, registration.StatusCode);
      await ReadEventAsync(reader, "browser");
      JsonElement status = await ReadEventAsync(reader, "status");
      Assert.Equal(sessionId, status.GetProperty("session").GetGuid());
      Assert.Equal("paused", status.GetProperty("status").GetString());
      AssertInterruptedPause(status.GetProperty("pauses"));

      string stopPath = $"/api/sessions/{sessionId}/executions/{receipt.ExecutionId}/stop";
      using HttpResponseMessage stale = await restarted.Client.PostAsJsonAsync(stopPath, new { expectedAction = "interrupt" });
      Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
      Assert.Equal(StopStatus.Stale, (await stale.Content.ReadFromJsonAsync<StopReceipt>(json))!.Status);
      using HttpResponseMessage unaddressedEnd = await restarted.Client.PostAsJsonAsync(stopPath, new { expectedAction = "endPaused" });
      Assert.Equal(HttpStatusCode.Conflict, unaddressedEnd.StatusCode);
      Assert.Equal(StopStatus.Stale, (await unaddressedEnd.Content.ReadFromJsonAsync<StopReceipt>(json))!.Status);
      using HttpResponseMessage ended = await restarted.Client.PostAsJsonAsync(stopPath,
          new { expectedAction = "endPaused", expectedInterruptId = snapshot.GetProperty("interruptId").GetGuid() });
      Assert.Equal(HttpStatusCode.OK, ended.StatusCode);
      Assert.Equal(StopAction.EndPaused, (await ended.Content.ReadFromJsonAsync<StopReceipt>(json))!.Action);
      JsonElement cleared = await ReadEventAsync(reader, "status");
      Assert.Equal(sessionId, cleared.GetProperty("session").GetGuid());
      Assert.Equal("idle", cleared.GetProperty("status").GetString());
      Assert.Equal(JsonValueKind.Null, cleared.GetProperty("pauses").ValueKind);
      JsonElement idle = await restarted.Client.GetFromJsonAsync<JsonElement>($"/api/sessions/{sessionId}/snapshot");
      Assert.NotEqual(Guid.Empty, idle.GetProperty("promptQueueInterruptId").GetGuid());
    } finally {
      releaseCleanup.TrySetResult();
      await server.DisposeAsync();
      database.Dispose();
    }
  }

  private static void AssertInterruptedPause(JsonElement pauses) {
    JsonElement pause = Assert.Single(pauses.EnumerateArray());
    Assert.Equal("interrupted", pause.GetProperty("reason").GetString());
    Assert.Equal(JsonValueKind.Null, pause.GetProperty("providerId").ValueKind);
    Assert.Equal(JsonValueKind.Null, pause.GetProperty("providerName").ValueKind);
    Assert.Equal(1, pause.GetProperty("agentCount").GetInt32());
  }

  private static async Task<JsonElement> ReadEventAsync(StreamReader reader, string expectedName) {
    string? name = null, data = null;
    while (true) {
      string? line = await reader.ReadLineAsync().WaitAsync(TestTimeout);
      Assert.NotNull(line);
      if (line.Length == 0 && name is not null)
        break;
      if (line.StartsWith("event: ", StringComparison.Ordinal))
        name = line[7..];
      else if (line.StartsWith("data: ", StringComparison.Ordinal))
        data = line[6..];
    }
    Assert.Equal(expectedName, name);
    Assert.NotNull(data);
    using JsonDocument document = JsonDocument.Parse(data);
    return document.RootElement.Clone();
  }

  private static async Task AssertVisibleAsync(HttpClient client, Guid[] newestFirst, Guid[] tabs) {
    Assert.Equal(newestFirst, (await client.GetFromJsonAsync<SessionIdPage>("/api/sessions", json))!.SessionIds);
    Assert.Equal(tabs, (await client.GetFromJsonAsync<WorkspaceTabSnapshot>("/api/workspace/tabs", json))!.Tabs);
  }

  private static async Task<Guid> CreateSessionAsync(HttpClient client) {
    using var body = new StringContent("{}", Encoding.UTF8, "application/json");
    using HttpResponseMessage response = await client.PostAsync("/api/sessions", body);
    Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    JsonElement created = await response.Content.ReadFromJsonAsync<JsonElement>();
    return created.GetProperty("sessionId").GetGuid();
  }

  private static async Task SendWithoutReadingAcknowledgementAsync(Uri origin, Guid sessionId,
      UserMessageSubmission submission, Task llmStarted) {
    using var deadline = new CancellationTokenSource(TestTimeout);
    using var connection = new TcpClient();
    await connection.ConnectAsync(origin.Host, origin.Port, deadline.Token);
    byte[] body = JsonSerializer.SerializeToUtf8Bytes(submission, json);
    string headers = $"POST /api/sessions/{sessionId}/message-submissions HTTP/1.1\r\n" +
        $"Host: {origin.Authority}\r\nX-Urd-Client: browser\r\nContent-Type: application/json\r\n" +
        $"Content-Length: {body.Length}\r\nConnection: close\r\n\r\n";
    await using NetworkStream stream = connection.GetStream();
    await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), deadline.Token);
    await stream.WriteAsync(body, deadline.Token);
    await llmStarted.WaitAsync(deadline.Token);
    // Closing without reading a single reply byte leaves the sender's outcome unknown.
  }

  private static async Task<SessionSnapshot> WaitForSettlementAsync(HttpClient client, Guid sessionId, Guid executionId) {
    using var deadline = new CancellationTokenSource(TestTimeout);
    SessionSnapshot? snapshot = null;
    while (snapshot?.LastSettlement?.ExecutionId != executionId) {
      snapshot = await client.GetFromJsonAsync<SessionSnapshot>($"/api/sessions/{sessionId}/snapshot",
          json, deadline.Token);
      if (snapshot?.LastSettlement?.ExecutionId != executionId)
        await Task.Delay(10, deadline.Token);
    }

    return snapshot;
  }

  private static async Task AssertCreationBlockedAsync(HttpClient client) {
    try {
      using var body = new StringContent("{}", Encoding.UTF8, "application/json");
      using HttpResponseMessage response = await client.PostAsync("/api/sessions", body);
      Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    } catch (HttpRequestException) {
      // Kestrel may have already closed its listener rather than returning the gate's 503.
    }
  }
}
