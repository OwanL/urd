using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Storage;

public sealed class ToolResultTimingTests {
  [Theory]
  [InlineData(-1, null)]
  [InlineData(4999, null)]
  [InlineData(5000, "Elapsed time: 5.0s\nOutput:\n")]
  [InlineData(66234, "Elapsed time: 66.2s\nOutput:\n")]
  public void ThresholdPrecedesRounding(int milliseconds, string? expected) =>
      Assert.Equal(expected, ToolResultProjection.ElapsedHeader(TimeSpan.FromMilliseconds(milliseconds)));

  [Fact]
  public async Task ReopenedResultsKeepTimingOutsidePrunedTextAndOffBackgroundStarts() {
    using var database = new TemporaryDatabase();
    ExecutionIdentity run;
    Guid request;
    const string report = "**Report**\n\nElapsed time: original text";
    const string body = "{\"count\":42}";
    using (UrdStore store = TestStore.Open(database)) {
      (run, request) = StartSlowCalls(database, store, "bash", "subagent", "ask_user");
      var output = ToolResultPruner.Prune("bash", JsonSerializer.SerializeToElement(new { }),
          new ToolOutput("{\n  \"count\": 42\n}", []));
      Assert.Equal(body, output.Text);
      var direct = new LlmToolResult("bash", ExecutionOutcome.Completed, output);
      Assert.True(store.Tools.Complete(run, request, direct));
      Assert.True(store.Tools.Complete(run, request, direct));
      Assert.True(store.Tools.Complete(run, request, new("subagent", ExecutionOutcome.Completed, new(report, []))));
      Assert.True(store.Tools.Complete(run, request, new("ask_user", ExecutionOutcome.Completed, new("answer", []))));
    }

    using UrdStore reopened = database.OpenCurrent();
    var transcript = new SessionTranscript(run.SessionId, reopened);
    LlmRequest next = reopened.SessionExecutions.CreateNextRequest(run)!;
    var results = next.Messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>()
        .ToDictionary(result => result.CallId, result => Assert.IsType<string>(result.Result));
    Assert.Matches(@"^Elapsed time: \d+\.\ds\nOutput:\n", results["bash"]);
    Assert.Equal(body, reopened.Tools.ReadOutput(run.SessionId, request, "bash")!.Text);
    var raw = await transcript.ReadToolCallTranscriptAsync(0, request, "bash", false);
    Assert.Equal(results["bash"], raw!.Output);
    Assert.Equal(body, raw.Output![raw.OutputBodyOffset!.Value..]);
    Assert.Equal("answer", results["ask_user"]);
    Assert.Equal("Started subagent#1", results["subagent"]);
    var start = await transcript.ReadToolCallTranscriptAsync(0, request, "subagent", false);
    Assert.Equal(results["subagent"], start!.Output);
    Assert.Null(start.OutputBodyOffset);
    var completion = await transcript.ReadToolCallTranscriptAsync(0, request, "subagent", true);
    Assert.Equal(next.Messages[^1].Text, completion!.Output);
    Assert.StartsWith("subagent#1 completed:\nElapsed time: ", completion.Output);
    Assert.Equal(report, completion.Output![completion.OutputBodyOffset!.Value..]);
    Assert.Equal(["Report", "Elapsed time: original text"],
        completion.OutputMarkdown!.SelectMany(block => block.Text).Select(piece => piece.Text));
    var clipped = await transcript.ReadToolCallTranscriptAsync(0, request, "subagent", true, 26);
    Assert.True(clipped!.OutputTruncated);
    Assert.Equal(completion.Output[..26], clipped.Output);
    Assert.Equal(26, clipped.OutputBodyOffset);
    Assert.Null(clipped.OutputMarkdown);
  }

  [Fact]
  public void UnavailableStartTimesDoNotBlockOrAnnotateAResult() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    var (run, request) = StartSlowCalls(database, store, "read", "bash");
    database.Execute("UPDATE execution_tools SET started_at = CASE WHEN name = 'bash' THEN 'invalid' END;");
    foreach (string call in new[] { "read", "bash" }) {
      Assert.True(store.Tools.Complete(run, request, new(call, ExecutionOutcome.Completed, new("saved", []))));
      var raw = store.Tools.ReadTranscript(run.SessionId, 0, request, call, false)!.Value.Transcript;
      Assert.Equal("saved", raw.Output);
      Assert.Null(raw.OutputBodyOffset);
    }
  }

  [Fact]
  public void HeaderFailureRollsBackTheResultAndRetryPreservesImagesAndErrors() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    var (run, request) = StartSlowCalls(database, store, "read");
    var result = new LlmToolResult("read", ExecutionOutcome.Failed,
        new("failure", [new DataContent(new byte[] { 1 }, "image/png")], IsError: true));
    database.Execute("""
      CREATE TRIGGER reject_header BEFORE INSERT ON execution_tool_result_headers
      BEGIN SELECT RAISE(ABORT, 'reject header'); END;
      """);
    Assert.Throws<SqliteException>(() => store.Tools.Complete(run, request, result));
    Assert.Null(Assert.Single(StoredTools.Read(database)).ResultJson);
    database.Execute("DROP TRIGGER reject_header;");
    Assert.True(store.Tools.Complete(run, request, result));
    Assert.Equal("failure", Assert.Single(StoredTools.Read(database)).Error);
    var messages = store.SessionExecutions.CreateNextRequest(run)!.Messages;
    var content = Assert.Single(messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>());
    var parts = Assert.IsType<AIContent[]>(content.Result);
    Assert.StartsWith("Elapsed time: ", Assert.IsType<TextContent>(parts[0]).Text);
    Assert.EndsWith("\nOutput:\nfailure", Assert.IsType<TextContent>(parts[0]).Text);
    Assert.Equal("image/png", Assert.IsType<DataContent>(parts[1]).MediaType);
  }

  [Fact]
  public void Schema78UpgradeRetriesWithoutAddingTimingToPastResults() {
    using var database = new TemporaryDatabase();
    ExecutionIdentity run;
    Guid request;
    var result = new LlmToolResult("bash", ExecutionOutcome.Completed, new("original", []));
    using (UrdStore store = TestStore.Open(database)) {
      (run, request) = StartSlowCalls(database, store, "bash");
      Assert.True(store.Tools.Complete(run, request, result));
    }
    database.RecreateSchema(78, "CREATE VIEW execution_tool_result_headers AS SELECT 1;");
    database.AssertMigrationFails(78, "execution_tool_result_headers");
    Assert.NotNull(Assert.Single(StoredTools.Read(database)).ResultJson);
    database.Execute("DROP VIEW execution_tool_result_headers;");
    using (UrdStore upgraded = database.OpenCurrent())
      Assert.True(upgraded.Tools.Complete(run, request, result));
    using UrdStore reopened = database.OpenCurrent();
    var messages = reopened.SessionExecutions.CreateNextRequest(run)!.Messages;
    var content = Assert.Single(messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>());
    Assert.Equal("original", content.Result);
    var transcript = reopened.Tools.ReadTranscript(run.SessionId, 0, request, "bash", false)!.Value.Transcript;
    Assert.Equal("original", transcript.Output);
    Assert.Null(transcript.OutputBodyOffset);
  }

  private static (ExecutionIdentity Run, Guid Request) StartSlowCalls(TemporaryDatabase database, UrdStore store,
      params string[] names) {
    var run = store.SubmitPrompt();
    Guid request = store.SessionExecutions.CreateNextRequest(run)!.RequestId;
    Assert.True(store.SessionExecutions.StartRequest(run, request));
    Assert.True(store.LlmResponses.Append(run, new(request, Guid.NewGuid(), 0, "", true)));
    var calls = names.Select(name => new LlmToolCall(name, name, JsonSerializer.SerializeToElement(new { }))).ToArray();
    Assert.True(store.LlmResponses.CompleteRequest(run, new(request, ExecutionOutcome.Completed, ToolCalls: calls)));
    foreach (string name in names)
      Assert.True(store.Tools.TryStart(run, request, name, background: name == "subagent"));
    database.Execute($"UPDATE execution_tools SET started_at = '{DateTimeOffset.UtcNow.AddMinutes(-1):O}';");
    return (run, request);
  }
}
