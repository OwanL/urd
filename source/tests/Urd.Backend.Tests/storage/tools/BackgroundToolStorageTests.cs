using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.Storage;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Storage;

public sealed class BackgroundToolStorageTests {
  [Fact]
  public async Task ConcurrentBackgroundClaimsAssignOneNumberPerSuccessfulStart() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    string[] calls = ["a", "b", "c", "d"];
    var (session, execution, request) = Begin(store, calls);
    var identity = new ExecutionIdentity(session, execution, 0);
    var starts = await Task.WhenAll(calls.Concat(calls).Select(call => Task.Run(() => {
      bool started = store.Tools.TryStart(identity, request, call, background: true, out long? number);
      Assert.Equal(started, number.HasValue);
      return number;
    })));
    Assert.Equal([1L, 2L, 3L, 4L], starts.OfType<long>().Order());
  }

  [Fact]
  public void FailedNumberSaveRollsBackTheClaimAndCounter() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    var (session, execution, request) = Begin(store, "retry");
    var identity = new ExecutionIdentity(session, execution, 0);
    database.Execute("""
      CREATE TRIGGER reject_start BEFORE INSERT ON execution_background_calls
      BEGIN SELECT RAISE(ABORT, 'reject start'); END;
      """);
    Assert.Throws<SqliteException>(() => store.Tools.TryStart(identity, request, "retry", background: true));
    database.Execute("DROP TRIGGER reject_start;");
    Assert.True(store.Tools.TryStart(identity, request, "retry", background: true, out long? number));
    Assert.Equal(1L, number);
  }

  [Fact]
  public void OnlyBackgroundResultsCanArriveAfterANewerRequestAndStop() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    var (session, execution, request) = Begin(store, "background", "foreground", "completed-foreground");
    var identity = new ExecutionIdentity(session, execution, 0);
    string rawArguments = StoredTools.Read(database)[0].ArgumentsJson;
    Assert.True(store.Tools.TryStart(identity, request, "background", background: true));
    Assert.True(store.Tools.TryStart(identity, request, "foreground"));
    Assert.True(store.Tools.TryStart(identity, request, "completed-foreground"));
    Assert.True(store.Tools.Complete(identity, request, Result("completed-foreground")));
    Assert.Equal(0L, database.Scalar("SELECT COUNT(*) FROM execution_tool_completions;")); // raw-sql: Foreground result saves must not create background completion events.
    Guid later = Guid.NewGuid();
    database.Execute($"""
      INSERT INTO execution_requests (request_id, run_id, request_index)
      VALUES ('{later:D}', '{execution:D}', 1);
      """);
    Assert.True(store.SessionExecutions.StartRequest(identity, later));
    Assert.True(store.LlmResponses.Append(identity, new(later, Guid.NewGuid(), 0, "streaming", false)));
    store.SessionExecutions.RequestStop(session, execution, ownsExecution: true);

    Assert.True(store.Tools.Complete(identity, request, Result("background")));
    Assert.False(store.Tools.Complete(identity, request, Result("foreground")));
    Assert.Equal(rawArguments, StoredTools.Read(database)[0].ArgumentsJson);
    Assert.NotNull(store.Tools.ReadOutput(session, request, "background"));
    Assert.Null(store.Tools.ReadOutput(session, request, "foreground"));
    Assert.Equal(1L, database.Scalar($"""SELECT COUNT(*) FROM execution_tool_completions WHERE session_id = '{session:D}' AND history_revision = 0 AND request_id = '{request:D}' AND call_id = 'background' AND claimed_request_id IS NULL AND published = 0;""")); // raw-sql: No completion reader exists yet; verify event identity and initial delivery state.
    Assert.Equal(0L, database.Scalar("SELECT COUNT(*) FROM execution_messages WHERE role = 3;")); // raw-sql: Completion saves must not append transcript rows during a newer streaming request.
  }

  [Fact]
  public void ExactRepeatRetainsOneCompletionIdentityAndOriginalImages() {
    using var database = new TemporaryDatabase();
    Guid session, execution, request;
    ExecutionIdentity identity;
    var result = new LlmToolResult("background", ExecutionOutcome.Completed,
        new ToolOutput("saved", [new DataContent(new byte[] { 1, 2, 3 }, "image/png")],
            JsonSerializer.SerializeToElement(new { saved = true })));
    string completionId;
    using (UrdStore store = TestStore.Open(database)) {
      (session, execution, request) = Begin(store, "background");
      identity = new ExecutionIdentity(session, execution, 0);
      Assert.True(store.Tools.TryStart(identity, request, result.CallId, background: true));
      Assert.True(store.Tools.Complete(identity, request, result));
      completionId = Assert.IsType<string>(database.Scalar("SELECT completion_id FROM execution_tool_completions;")); // raw-sql: No reader exposes the durable future transcript message identity.
      Assert.NotEqual(Guid.Empty, Guid.Parse(completionId));
      Assert.True(store.Tools.Complete(identity, request, result));
      Assert.False(store.Tools.Complete(identity, request,
          result with { Output = result.Output with { Text = "changed" } }));
    }

    using UrdStore reopened = UrdStore.Open(database.Path);
    Assert.True(reopened.Tools.Complete(identity, request, result));
    Assert.Equal(1L, database.Scalar("SELECT COUNT(*) FROM execution_tool_completions;")); // raw-sql: No reader exposes completion count; exact repeats must not create delivery duplicates.
    Assert.Equal(completionId, database.Scalar("SELECT completion_id FROM execution_tool_completions;")); // raw-sql: Exact repeats must preserve the future transcript message identity across reopen.
    ToolOutput saved = Assert.IsType<ToolOutput>(reopened.Tools.ReadOutput(session, request, result.CallId));
    Assert.Equal(result.Output.Text, saved.Text);
    Assert.True(JsonElement.DeepEquals(result.Output.Details!.Value, saved.Details!.Value));
    DataContent image = Assert.Single(saved.Images);
    Assert.Equal("image/png", image.MediaType);
    Assert.Equal(new byte[] { 1, 2, 3 }, image.Data.ToArray());
  }

  [Fact]
  public void BackgroundResultsKeepIdentityRevisionStartedOriginAndSettlementFences() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    var (session, execution, request) = Begin(store, "background", "unstarted");
    var identity = new ExecutionIdentity(session, execution, 0);
    Assert.True(store.Tools.TryStart(identity, request, "background", background: true));
    LlmToolResult result = Result("background");
    Assert.False(store.Tools.Complete(identity with { SessionId = Guid.NewGuid() }, request, result));
    Assert.False(store.Tools.Complete(identity with { ExecutionId = Guid.NewGuid() }, request, result));
    Assert.False(store.Tools.Complete(identity with { HistoryRevision = 1 }, request, result));
    Assert.False(store.Tools.Complete(identity, Guid.NewGuid(), result));
    Assert.False(store.Tools.Complete(identity, request, Result("missing")));
    Assert.False(store.Tools.Complete(identity, request, Result("unstarted")));
    database.ForceHistoryRevision(1);
    Assert.False(store.Tools.Complete(identity, request, result));
    database.ForceHistoryRevision(0);
    database.Execute("UPDATE execution_requests SET outcome = 1;");
    Assert.False(store.Tools.Complete(identity, request, result));
    database.Execute("UPDATE execution_requests SET outcome = 0; UPDATE execution_runs SET outcome = 0;");
    Assert.False(store.Tools.Complete(identity, request, result));
    Assert.All(StoredTools.Read(database), tool => {
      Assert.Null(tool.ResultJson);
      Assert.Null(tool.Outcome);
    });
    Assert.Equal(0L, database.Scalar("SELECT COUNT(*) FROM execution_tool_completions;")); // raw-sql: No completion reader exists; fenced writes must leave no deliverable event.
  }

  [Fact]
  public void FailedCompletionEventCommitRollsBackResultAndEventTogether() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    var (session, execution, request) = Begin(store, "background");
    var identity = new ExecutionIdentity(session, execution, 0);
    Assert.True(store.Tools.TryStart(identity, request, "background", background: true));
    database.Execute("""
      CREATE TABLE test_parent (id INTEGER PRIMARY KEY);
      CREATE TABLE test_child (parent_id INTEGER REFERENCES test_parent(id) DEFERRABLE INITIALLY DEFERRED);
      CREATE TRIGGER fail_completion AFTER INSERT ON execution_tool_completions
      BEGIN INSERT INTO test_child VALUES (1); END;
      """);
    Assert.Throws<SqliteException>(() => store.Tools.Complete(identity, request, Result("background")));
    StoredTool tool = Assert.Single(StoredTools.Read(database));
    Assert.True(tool.Started);
    Assert.Null(tool.Outcome);
    Assert.Null(tool.ResultJson);
    Assert.Null(store.Tools.ReadOutput(session, request, tool.CallId));
    Assert.Equal(0L, database.Scalar("SELECT COUNT(*) FROM execution_tool_completions;")); // raw-sql: No completion reader exists; verify a deferred event failure rolls back the entire transaction.
    database.Execute("DROP TRIGGER fail_completion;");
    Assert.True(store.Tools.Complete(identity, request, Result("background")));
    Assert.NotNull(store.Tools.ReadOutput(session, request, tool.CallId));
    Assert.Equal(1L, database.Scalar("SELECT COUNT(*) FROM execution_tool_completions;")); // raw-sql: Retrying the rolled-back save must create exactly one deliverable event.
  }

  private static LlmToolResult Result(string callId) =>
      new(callId, ExecutionOutcome.Completed, new ToolOutput("saved", []));

  private static (Guid Session, Guid Execution, Guid Request) Begin(UrdStore store, params string[] calls) {
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id, execution = Guid.NewGuid();
    store.UserMessages.Submit(session, 0,
        new(Guid.NewGuid(), 0, "request", TestLlmSelection.Default), true, execution);
    var identity = new ExecutionIdentity(session, execution, 0);
    Guid request = store.SessionExecutions.CreateNextRequest(identity)!.RequestId;
    Assert.True(store.SessionExecutions.StartRequest(identity, request));
    Assert.True(store.LlmResponses.Append(identity, new(request, Guid.NewGuid(), 0, "", true)));
    Assert.True(store.LlmResponses.CompleteRequest(identity,
        new(request, ExecutionOutcome.Completed, ToolCalls: calls.Select(callId =>
            new LlmToolCall(callId, "fake", JsonSerializer.SerializeToElement(new { background = true }))).ToArray())));
    return (session, execution, request);
  }
}
