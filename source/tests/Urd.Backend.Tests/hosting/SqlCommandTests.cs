using System.Text.Json;
using Urd.Backend.Tests.Support;
using Urd.Core.Compaction;
using Urd.Core.Execution;
using Urd.Core.Sessions;
using Urd.Core.Storage;
using Urd.Server;
using Xunit;

namespace Urd.Backend.Tests.Hosting;

public sealed class SqlCommandTests {
  [Fact]
  public async Task HelpIsAvailableWithoutAProfileAndWarnsAboutRawData() {
    var (exit, output, error) = await Run(["--help"], null);
    Assert.Equal(0, exit);
    Assert.Equal(SqlCommand.Help + Environment.NewLine, output);
    Assert.Empty(error);
    Assert.Contains("stored credentials", output, StringComparison.Ordinal);
    Assert.Contains("Bash inputs and results can enter chat history", output, StringComparison.Ordinal);
    Assert.Contains("$session", output, StringComparison.Ordinal);
  }

  [Fact]
  public async Task HelpExamplesRunThroughTheSelectedProfile() {
    if (!ProfileDiscovery.Supported)
      return;
    using var database = new TemporaryDatabase();
    ServerOptions options = RunningServer.OptionsFor(database);
    await using var server = new RunningServer(options);
    await server.WaitForReadyAsync();

    string[] examples = SqlCommand.Help.Split('\n').Select(line => line.Trim())
        .Where(line => line.StartsWith("urd sql ", StringComparison.Ordinal) && !line.Contains("<<'SQL'", StringComparison.Ordinal))
        .ToArray();
    Assert.Equal(6, examples.Length);
    foreach (string example in examples) {
      string[] args = ParseExample(example);
      var (exit, output, error) = await Run(args, options.DataRoot);
      if ((args[0] is "--cache" or "--instructions") && exit == 1) {
        Assert.Equal($"The {args[0][2..]} database is unavailable. SQL does not create databases.", error.Trim());
        continue;
      }
      Assert.Equal(0, exit);
      Assert.Empty(error);
      using JsonDocument result = JsonDocument.Parse(output);
      Assert.Equal(new[] { "version", "columns", "rows" }, result.RootElement.EnumerateObject().Select(property => property.Name));
    }

    using JsonDocument tables = JsonDocument.Parse((await Run(["--tables"], options.DataRoot)).Output);
    Assert.Equal(TemporaryDatabase.CurrentSchemaVersion, tables.RootElement.GetProperty("version").GetInt64());
    Assert.Contains(tables.RootElement.GetProperty("rows").EnumerateArray(), row => row[1].GetString() == "execution_tools");
    var (schemaExit, schemaOutput, _) = await Run(["--schema", "execution_tools"], options.DataRoot);
    Assert.Equal(0, schemaExit);
    Assert.Contains("execution_tools", schemaOutput, StringComparison.Ordinal);
  }

  [Fact]
  public async Task HelpPromptQueryReturnsRecentHumanPromptsFromBoundCurrentHistory() {
    if (!ProfileDiscovery.Supported)
      return;
    using var database = new TemporaryDatabase();
    Guid session = Guid.NewGuid(), child = Guid.NewGuid(), closed = Guid.NewGuid();
    using (UrdStore store = TestStore.Open(database)) {
      store.Sessions.CreatePrimary(session);
      store.Sessions.CreateSubagent(child, session, "assignment");
      store.Sessions.CreatePrimary(closed);
      TranscriptWorkFixture.AppendWithAgentQuestion(store, session).Turn.Settle(store);
      TranscriptWorkFixture.Append(store, closed, 1).Settle(store);
      Assert.True(store.DeletePrimarySession(closed));

      Guid assignment = store.UserMessages.AdmitAssignment(child, 0, "agent assignment", null,
          TestLlmSelection.Default, session, accepting: true);
      Complete(new(child, assignment, 0));
      Guid run = Guid.NewGuid(), input = Guid.NewGuid();
      Assert.True(store.UserMessages.Submit(session, 0, new(input, 0, "original", TestLlmSelection.Default), true, run).NewlyAccepted);
      Complete(new(session, run, 0));
      MessageEditReceipt edit = store.MessageEdits.Replace(session, new(Guid.NewGuid(),
          new(run, input, MessageRole.User, 0), "replacement", TestLlmSelection.Default));
      var edited = new ExecutionIdentity(session, edit.ExecutionId, edit.HistoryRevision);
      Guid request = TranscriptWorkFixture.StartRequest(store, edited);
      var history = store.Compactions.ReadContext(session, edit.HistoryRevision);
      Assert.True(store.Compactions.Save(session, edited.ExecutionId, edit.HistoryRevision,
          new(history, history.Messages.Count - 1, 100, CompactionReason.Threshold), new("summary", 50)));
      Complete(edited, request);

      void Complete(ExecutionIdentity identity, Guid? started = null) {
        Guid next = started ?? TranscriptWorkFixture.StartRequest(store, identity);
        Assert.True(store.LlmResponses.Append(identity, new(next, Guid.NewGuid(), 0, "answer", true)));
        Assert.True(store.LlmResponses.CompleteRequest(identity, new(next, ExecutionOutcome.Completed)));
        Assert.NotNull(store.SessionExecutions.TryFinish(identity.SessionId, identity.ExecutionId, ExecutionOutcome.Completed));
      }
    }

    ServerOptions options = RunningServer.OptionsFor(database);
    await using var server = new RunningServer(options);
    await server.WaitForReadyAsync();

    string help = SqlCommand.Help;
    int queryStart = help.IndexOf("urd sql <<'SQL'", StringComparison.Ordinal);
    Assert.True(queryStart >= 0);
    queryStart = help.IndexOf('\n', queryStart) + 1;
    int queryEnd = help.IndexOf("\nSQL", queryStart, StringComparison.Ordinal);
    Assert.True(queryEnd > queryStart);
    string query = help[queryStart..queryEnd].Trim();

    async Task<string[]> ReadPrompts(Guid boundSession) {
      var response = await ProfileDiscovery.QueryAsync(options.DataRoot,
          ["sql", "profile", query, boundSession.ToString("D"), ""]);
      Assert.NotNull(response);
      Assert.NotNull(response.Value.Result);
      using JsonDocument result = JsonDocument.Parse(response.Value.Result);
      Assert.False(result.RootElement.TryGetProperty("Error", out _));
      return result.RootElement.GetProperty("Rows").EnumerateArray()
          .Select(row => row[1].GetString()!).ToArray();
    }

    Assert.Equal(new[] { "replacement", "request" }, await ReadPrompts(session));
    Assert.Empty(await ReadPrompts(child));
    Assert.Empty(await ReadPrompts(closed));
  }

  [Fact]
  public async Task StdinValidationMalformedQueryAndStaleProfileAreReported() {
    if (!ProfileDiscovery.Supported)
      return;
    using var database = new TemporaryDatabase();
    ServerOptions options = RunningServer.OptionsFor(database);
    await using var server = new RunningServer(options);
    await server.WaitForReadyAsync();

    var (stdinExit, stdinOutput, stdinError) = await Run([], options.DataRoot, new StringReader("SELECT 7 AS Answer, X'FB', 'Rows';"));
    Assert.Equal(0, stdinExit);
    Assert.Empty(stdinError);
    using JsonDocument value = JsonDocument.Parse(stdinOutput);
    Assert.Equal("Answer", value.RootElement.GetProperty("columns")[0].GetString());
    JsonElement row = value.RootElement.GetProperty("rows")[0];
    Assert.Equal(7, row[0].GetInt32());
    Assert.Equal("""{"base64":"+w=="}""", row[1].GetRawText());
    Assert.Equal("Rows", row[2].GetString());
    var (bothExit, _, bothError) = await Run(["SELECT 1"], options.DataRoot, new StringReader("SELECT 2"));
    Assert.Equal(2, bothExit);
    Assert.Contains("argument or on stdin", bothError, StringComparison.Ordinal);
    var (badExit, _, badError) = await Run([], options.DataRoot, new StringReader("sensitive_token 1"));
    Assert.Equal(1, badExit);
    Assert.Contains("syntax error", badError, StringComparison.Ordinal);
    Assert.DoesNotContain("sensitive_token", badError, StringComparison.Ordinal);
    var (largeExit, _, largeError) = await Run([], options.DataRoot, new StringReader("SELECT '" + new string('☃', 3000) + "'"));
    Assert.Equal(1, largeExit);
    Assert.Contains("16 KiB", largeError, StringComparison.Ordinal);
    var (schemaExit, _, schemaError) = await Run(["--schema", "missing_table"], options.DataRoot);
    Assert.Equal(1, schemaExit);
    Assert.Contains("No table or view", schemaError, StringComparison.Ordinal);

    var (staleExit, _, staleError) = await Run(["SELECT 1"], Path.Combine(options.DataRoot, "missing"));
    Assert.Equal(1, staleExit);
    Assert.Contains("Check that Urd is running with SQL support.", staleError, StringComparison.Ordinal);
  }

  private static string[] ParseExample(string example) {
    string command = example["urd sql ".Length..];
    if (command.StartsWith('\''))
      return [command[1..^1]];
    int quoted = command.IndexOf(" '", StringComparison.Ordinal);
    if (quoted < 0)
      return command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    string[] prefix = command[..quoted].Split(' ', StringSplitOptions.RemoveEmptyEntries);
    string query = command[(quoted + 2)..^1];
    return [.. prefix, query];
  }

  private static async Task<(int Exit, string Output, string Error)> Run(string[] args, string? root,
      TextReader? input = null) {
    using var output = new StringWriter();
    using var error = new StringWriter();
    int exit = await SqlCommand.RunAsync(args, root, output, error, input);
    return (exit, output.ToString(), error.ToString());
  }
}
