using System.Net;
using System.Net.Http.Json;
using Urd.Backend.Tests.Support;
using Urd.Core.Compaction;
using Urd.Core.Execution;
using Urd.Core.Sessions;
using Xunit;
using static Urd.Backend.Tests.Support.HttpTest;
using static Urd.Backend.Tests.Support.ScriptedResponses;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Hosting;

public sealed class CompactionDeleteRoutesTests {
  [Fact]
  public async Task DeleteCancelsQueuedOperationAndDuplicateReturnsSameReceipt() {
    using var database = new TemporaryDatabase();
    var entered = Signal();
    var release = Signal();
    int calls = 0;
    var client = new ScriptedChatClient(token => Interlocked.Increment(ref calls) == 2
        ? Paused(entered, release, token) : Complete(token));
    await using var server = new RunningServer(RunningServer.OptionsForIsolatedWorkspace(database), createClient: () => client);
    try {
      await server.WaitForReadyAsync();
      Guid sessionId = await CreateSessionAsync(server.Client);
      string session = $"/api/sessions/{sessionId}";
      Task<SessionSnapshot> SnapshotAsync() => ReadJsonAsync<SessionSnapshot>(server.Client, HttpMethod.Get, $"{session}/snapshot");
      Task<UserMessageReceipt> SendAsync(string text) => ReadJsonAsync<UserMessageReceipt>(server.Client,
          HttpMethod.Post, $"{session}/message-submissions",
          JsonContent.Create(new UserMessageSubmission(Guid.NewGuid(), 0, text, TestLlmSelection.Default), options: JsonOptions));

      UserMessageReceipt first = await SendAsync(new string('x', 100_000));
      await SettledAsync(first.ExecutionId!.Value, SnapshotAsync);
      await SendAsync("busy");
      await entered.Task.WaitAsync(TestTimeout);

      var request = new ManualCompactionRequest(Guid.NewGuid(), 0, TestLlmSelection.Default with { ContextWindow = 8_192 });
      var queued = await ReadJsonAsync<CompactionReceipt>(server.Client, HttpMethod.Post,
          $"{session}/compactions", JsonContent.Create(request, options: JsonOptions));
      Assert.True(queued.Queued);

      Task<CompactionReceipt> DeleteAsync() => ReadJsonAsync<CompactionReceipt>(server.Client, HttpMethod.Delete,
          $"{session}/compactions/operations/{request.OperationId}", JsonBody("{}"));
      CompactionReceipt cancelled = await DeleteAsync();
      Assert.Equal(request.OperationId, cancelled.ExecutionId);
      Assert.False(cancelled.Queued);
      Assert.Equal(ExecutionOutcome.Cancelled, cancelled.Outcome);
      Assert.Equal(cancelled, await DeleteAsync());
      Assert.Null((await SnapshotAsync()).QueuedCompactionId);
    } finally {
      release.TrySetResult();
    }
  }

  [Fact]
  public async Task DeleteRejectsInvalidAndUnavailableOperations() {
    using var database = new TemporaryDatabase();
    await using var server = new RunningServer(RunningServer.OptionsForIsolatedWorkspace(database));
    await server.WaitForReadyAsync();
    Guid sessionId = await CreateSessionAsync(server.Client);
    Task RejectAsync(Guid session, Guid operation, HttpStatusCode status, string body = "{}", bool marker = true) =>
        AssertStatusAsync(server.Client, HttpMethod.Delete, $"/api/sessions/{session}/compactions/operations/{operation}",
            status, JsonBody(body), marker);

    await RejectAsync(sessionId, Guid.Empty, HttpStatusCode.BadRequest);
    await RejectAsync(Guid.NewGuid(), Guid.NewGuid(), HttpStatusCode.NotFound);
    await RejectAsync(sessionId, Guid.NewGuid(), HttpStatusCode.Conflict);
    await RejectAsync(sessionId, Guid.NewGuid(), HttpStatusCode.BadRequest, """{"unexpected":true}""");
    await RejectAsync(sessionId, Guid.NewGuid(), HttpStatusCode.Forbidden, marker: false);
  }
}
