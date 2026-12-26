using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class SessionTranscriptCommandTests {
  [Fact]
  public async Task ReadReturnsCurrentHistoryChronologicallyWithMessagesAndToolResults() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    Guid sessionId = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    TranscriptWorkFixture turn = TranscriptWorkFixture.Append(store, sessionId, 1);
    turn.Settle(store);

    await using var sessions = new SessionManager(store, _ => throw new InvalidOperationException("No model request."));
    object result = await new SessionTranscriptCommands(sessions).Read(sessionId);
    using JsonDocument body = JsonDocument.Parse(JsonSerializer.Serialize(result, ProfileOperations.Json));
    JsonElement root = body.RootElement;
    Assert.Equal(sessionId, root.GetProperty("sessionId").GetGuid());
    Assert.Equal(0, root.GetProperty("historyRevision").GetInt64());
    Assert.Equal("completed", root.GetProperty("lastSettlement").GetProperty("outcome").GetString());
    Assert.False(root.GetProperty("hasMoreHistory").GetBoolean());
    Assert.False(root.GetProperty("truncated").GetBoolean());

    JsonElement[] entries = root.GetProperty("entries").EnumerateArray().ToArray();
    Assert.Equal("human", entries[0].GetProperty("role").GetString());
    Assert.Equal("request", entries[0].GetProperty("text").GetString());
    Assert.Equal("answer", entries[^1].GetProperty("text").GetString());
    int toolIndex = Array.FindIndex(entries, entry => entry.GetProperty("kind").GetString() == "toolCall");
    Assert.InRange(toolIndex, 1, entries.Length - 2);
    JsonElement tool = entries[toolIndex].GetProperty("tool");
    Assert.Equal("fake", tool.GetProperty("name").GetString());
    Assert.Equal("tool-0", tool.GetProperty("callId").GetString());
    Assert.Contains("result", tool.GetProperty("result").GetString(), StringComparison.Ordinal);
  }

  [Fact]
  public async Task FailedTurnBeforeDeliveryIsVisibleWithoutLeakingTheError() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    Guid id = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    ExecutionIdentity run = TranscriptWorkFixture.Begin(store, id);
    Guid request = store.SessionExecutions.CreateNextRequest(run)!.RequestId;
    Assert.True(store.LlmResponses.CompleteRequest(run, new(request, ExecutionOutcome.Failed, "private failure")));
    Assert.NotNull(store.SessionExecutions.TryFinish(id, run.ExecutionId, ExecutionOutcome.Failed));

    await using var sessions = new SessionManager(store, _ => throw new InvalidOperationException("No model request."));
    var result = JsonSerializer.SerializeToElement(await new SessionTranscriptCommands(sessions).Read(id), ProfileOperations.Json);
    Assert.Empty(result.GetProperty("entries").EnumerateArray());
    var settlement = result.GetProperty("lastSettlement");
    Assert.Equal(run.ExecutionId, settlement.GetProperty("executionId").GetGuid());
    Assert.Equal("failed", settlement.GetProperty("outcome").GetString());
    Assert.DoesNotContain("private failure", result.GetRawText(), StringComparison.Ordinal);
  }

  [Fact]
  public async Task LastSelectsHistoryEntriesAndRejectsOutOfRangeValues() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    Guid sessionId = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    TranscriptWorkFixture turn = TranscriptWorkFixture.Append(store, sessionId, 1);
    turn.Settle(store);

    await using var sessions = new SessionManager(store, _ => throw new InvalidOperationException("No model request."));
    var command = new SessionTranscriptCommands(sessions);
    object result = await command.Read(sessionId, last: 1);
    using JsonDocument body = JsonDocument.Parse(JsonSerializer.Serialize(result, ProfileOperations.Json));
    JsonElement root = body.RootElement;
    JsonElement entry = Assert.Single(root.GetProperty("entries").EnumerateArray());
    Assert.Equal("answer", entry.GetProperty("text").GetString());
    Assert.True(root.GetProperty("hasMoreHistory").GetBoolean());
    Assert.False(root.GetProperty("truncated").GetBoolean());

    string cursor = root.GetProperty("nextCursor").GetString()!;
    object older = await command.Read(sessionId, cursor: cursor);
    var previous = JsonSerializer.SerializeToElement(older, ProfileOperations.Json);
    Assert.Equal(JsonValueKind.Null, previous.GetProperty("nextCursor").ValueKind);
    Assert.False(previous.TryGetProperty("lastSettlement", out _));
    Assert.Equal("request", previous.GetProperty("entries")[0].GetProperty("text").GetString());
    Assert.DoesNotContain(previous.GetProperty("entries").EnumerateArray(),
        item => item.TryGetProperty("text", out var text) && text.GetString() == "answer");
    await Assert.ThrowsAsync<CliException>(() => command.Read(sessionId, cursor: "not a cursor"));
    database.ForceHistoryRevision(1);
    await Assert.ThrowsAsync<HistoryRevisionConflictException>(() => command.Read(sessionId, cursor: cursor));
    await Assert.ThrowsAsync<CliException>(() => command.Read(sessionId, last: 0));
    await Assert.ThrowsAsync<CliException>(() => command.Read(sessionId, last: 61));
  }

  [Fact]
  public async Task SerializedReplyStaysWithin64KAndReportsTruncation() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    Guid sessionId = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    string text = new('\u0001', 10_000);
    for (int index = 0; index < 4; index++) {
      Guid runId = Guid.NewGuid();
      var submission = new UserMessageSubmission(Guid.NewGuid(), 0, text, TestLlmSelection.Default);
      Assert.True(store.UserMessages.Submit(sessionId, 0, submission, accepting: true, runId).NewlyAccepted);
      var execution = new ExecutionIdentity(sessionId, runId, 0);
      Guid requestId = TranscriptWorkFixture.StartRequest(store, execution);
      Assert.True(store.LlmResponses.Append(execution, new(requestId, Guid.NewGuid(), 0, text, true)));
      Assert.True(store.LlmResponses.CompleteRequest(execution, new(requestId, ExecutionOutcome.Completed)));
      Assert.NotNull(store.SessionExecutions.TryFinish(sessionId, runId, ExecutionOutcome.Completed));
    }

    await using var sessions = new SessionManager(store, _ => throw new InvalidOperationException("No model request."));
    object result = await new SessionTranscriptCommands(sessions).Read(sessionId, last: 60);
    byte[] reply = JsonSerializer.SerializeToUtf8Bytes(new { result }, ProfileOperations.Json);
    Assert.InRange(reply.Length, 1, ProfileDiscovery.MaximumResponse);
    using JsonDocument body = JsonDocument.Parse(reply);
    JsonElement root = body.RootElement.GetProperty("result");
    Assert.True(root.GetProperty("truncated").GetBoolean());
    Assert.True(root.GetProperty("hasMoreHistory").GetBoolean());
    JsonElement[] entries = root.GetProperty("entries").EnumerateArray().ToArray();
    Assert.InRange(entries.Length, 1, 7);
    Assert.All(entries, entry => Assert.True(entry.GetProperty("textTruncated").GetBoolean()));

    int count = entries.Length;
    var command = new SessionTranscriptCommands(sessions);
    while (root.GetProperty("nextCursor").GetString() is { } cursor) {
      root = JsonSerializer.SerializeToElement(await command.Read(sessionId, cursor: cursor), ProfileOperations.Json);
      int returned = root.GetProperty("entries").GetArrayLength();
      Assert.InRange(returned, 1, 8 - count);
      count += returned;
    }
    Assert.Equal(8, count);
  }
}
