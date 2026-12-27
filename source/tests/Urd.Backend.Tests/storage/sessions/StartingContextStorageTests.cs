using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using Urd.Backend.Tests.Support;
using Urd.Core.Context;
using Urd.Core.Execution;
using Urd.Core.Providers;
using Urd.Core.Storage;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Storage;

public sealed class StartingContextStorageTests {
  [Fact]
  public void OrderedInstructionsAndToolDeclarationsSurviveReopen() {
    using var database = new TemporaryDatabase();
    Guid session;
    const string firstSchema = "{\"type\":\"object\",\"properties\":{\"zeta\":{\"type\":\"string\"},\"alpha\":{\"type\":\"integer\"}},\"$defs\":{\"Later\":{\"type\":\"boolean\"},\"Earlier\":{\"type\":\"null\"}}}";
    const string secondSchema = "{\"type\":\"array\",\"items\":{\"type\":\"string\"}}";
    StartingContext expected = Context(
        "You are Urd — assist with café requests. 🌍\nKeep this exact.",
        "Developer instruction: naïve façade; preserve order.",
        Tool("zeta_tool", "First tool — exact description.", firstSchema),
        Tool("alpha_tool", "Second tool.", secondSchema)) with { InstructionPaths = [@"C:\project\AGENTS.md"] };
    expected.Instructions[0].Contents.Add(new TextContent("Another text block.\n"));

    using (UrdStore store = TestStore.Open(database))
      session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    Save(database.Path, session, expected);

    using UrdStore reopened = UrdStore.Open(database.Path);
    StartingContext restored = Assert.IsType<StartingContext>(reopened.StartingContexts.Read(session));
    Assert.True(((IList<ChatMessage>)restored.Instructions).IsReadOnly);
    Assert.True(((IList<AIFunctionDeclaration>)restored.Tools).IsReadOnly);
    Assert.Equal(new[] { ChatRole.System, new ChatRole("developer") }, restored.Instructions.Select(message => message.Role));
    Assert.Equal(expected.Instructions.Select(message => message.Text), restored.Instructions.Select(message => message.Text));
    Assert.Equal(expected.Instructions[0].Contents.OfType<TextContent>().Select(content => content.Text),
        restored.Instructions[0].Contents.OfType<TextContent>().Select(content => content.Text));
    Assert.Equal(new[] { "zeta_tool", "alpha_tool" }, restored.Tools.Select(tool => tool.Name));
    Assert.Equal(new[] { "First tool — exact description.", "Second tool." },
        restored.Tools.Select(tool => tool.Description));
    Assert.Equal(new[] { firstSchema, secondSchema }, restored.Tools.Select(tool => tool.JsonSchema.GetRawText()));
    Assert.Equal(expected.InstructionPaths, restored.InstructionPaths);
  }

  [Fact]
  public void LegacySubagentDeclarationRestoresUserInputAndBackgroundOptions() {
    using var database = new TemporaryDatabase();
    Guid session;
    using (UrdStore store = TestStore.Open(database))
      session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;

    StartingContext legacy = Context("system", "developer",
        Tool("subagent", "Legacy subagent declaration.", "{\"type\":\"object\",\"properties\":{\"context\":{\"type\":\"string\"}}}"));
    Save(database.Path, session, legacy);

    using UrdStore reopened = UrdStore.Open(database.Path);
    StartingContext restored = Assert.IsType<StartingContext>(reopened.StartingContexts.Read(session));
    JsonElement properties = Assert.Single(restored.Tools).JsonSchema.GetProperty("properties");
    Assert.False(properties.TryGetProperty("context", out _));
    Assert.True(properties.TryGetProperty("includeUserInput", out _));
    Assert.True(properties.TryGetProperty("background", out _));
    Assert.Null(restored.InstructionPaths);
  }

  [Theory]
  [InlineData("timeout", """{ "type": "number", "description": "Wall-clock timeout in seconds (defaults to 120)", "exclusiveMinimum": 0 }""")]
  [InlineData("timeoutSeconds", """{ "type": "number", "description": "Wall-clock limit in seconds, not milliseconds (default 120)", "exclusiveMinimum": 0, "maximum": 3600 }""")]
  public async Task ReopeningLegacyBashOffersWorkdirAndTimeoutWithoutRewritingHistory(string name, string timeout) {
    if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
      return;
    using var database = new TemporaryDatabase();
    Guid session;
    using (UrdStore store = TestStore.Open(database))
      session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    string schema = $$"""
      {
        "type": "object",
        "properties": {
          "command": { "type": "string", "description": "Bash command to execute" },
          "{{name}}": {{timeout}},
          "background": { "type": "boolean", "description": "Run in the background and deliver the result separately; omitted or false waits for the result." }
        },
        "required": ["command"]
      }
      """;
    Save(database.Path, session, Context("system", "developer", Tool("bash", "Previous Bash", schema)));

    using UrdStore reopened = UrdStore.Open(database.Path);
    await using var processes = new UnixChatProcesses("/bin/bash");
    var bash = new BashTool(processes, new Dictionary<string, string>());
    var catalog = new ToolCatalog([bash]);
    StartingContext saved = Assert.IsType<StartingContext>(reopened.StartingContexts.Read(session));
    var offered = catalog.Restore(saved.Tools, ModelFamily.Other);
    JsonElement properties = Assert.Single(offered).JsonSchema.GetProperty("properties");
    Assert.False(properties.TryGetProperty("timeout", out _));
    Assert.Equal(3600, properties.GetProperty("timeoutSeconds").GetProperty("maximum").GetInt32());
    Assert.Equal("string", properties.GetProperty("workdir").GetProperty("type").GetString());
    Assert.True(properties.TryGetProperty("background", out _));
    Assert.True(JsonElement.DeepEquals(JsonElement.Parse(schema), Assert.Single(saved.Tools).JsonSchema));

    var call = new LlmToolCall("legacy", "bash", JsonElement.Parse("""{"command":":","timeout":120000}"""));
    var result = await ToolInvoker.InvokeAsync(Guid.NewGuid(), call, catalog.Tools, offered,
        Path.GetDirectoryName(database.Path), false, false, static () => false, CancellationToken.None);
    Assert.NotNull(result);
    Assert.Contains("120 seconds", result.Output.Text, StringComparison.Ordinal);

    var incompatible = Tool("bash", "Other Bash", schema.Replace("in seconds", "in milliseconds", StringComparison.Ordinal));
    Assert.Same(incompatible, Assert.Single(catalog.Restore([incompatible], ModelFamily.Other)));
  }

  [Fact]
  public void FirstSavedStartingContextIsNotOverwritten() {
    using var database = new TemporaryDatabase();
    Guid session;
    StartingContext first = Context("Initial system prompt.", "Initial developer prompt.",
        Tool("initial_tool", "Initial declaration.", "{\"type\":\"object\"}"));
    StartingContext later = Context("Changed system prompt.", "Changed developer prompt.",
        Tool("later_tool", "Changed declaration.", "{\"type\":\"array\"}"));

    using (UrdStore store = TestStore.Open(database))
      session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    Save(database.Path, session, first);
    Save(database.Path, session, later);

    using UrdStore reopened = UrdStore.Open(database.Path);
    StartingContext restored = Assert.IsType<StartingContext>(reopened.StartingContexts.Read(session));
    Assert.Equal("Initial system prompt.", restored.Instructions[0].Text);
    Assert.Equal("Initial developer prompt.", restored.Instructions[1].Text);
    Assert.Equal("initial_tool", Assert.Single(restored.Tools).Name);
  }

  [Fact]
  public void SnapshotsAreExactByBoundaryWhileCurrentReadUsesInitialBoundary() {
    using var database = new TemporaryDatabase();
    Guid session;
    using (UrdStore store = TestStore.Open(database))
      session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;

    StartingContext initial = Context("initial instructions", "initial developer");
    StartingContext afterCompaction = Context("compacted instructions", "compacted developer");
    Guid compaction = Guid.NewGuid();
    Save(database.Path, session, initial);
    Save(database.Path, session, afterCompaction, compaction);

    using UrdStore reopened = UrdStore.Open(database.Path);
    Assert.Equal("initial instructions", reopened.StartingContexts.Read(session)!.Instructions[0].Text);
    Assert.Equal(compaction, reopened.StartingContexts.Read(session, compaction)!.BoundaryId);
    Assert.Equal("compacted instructions", reopened.StartingContexts.Read(session, compaction)!.Instructions[0].Text);
  }

  [Fact]
  public void StartRequestRejectsContextFromAnObsoleteBoundaryWithoutPlacement() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    Guid execution = Guid.NewGuid();
    var identity = new ExecutionIdentity(session, execution, 0);
    store.UserMessages.Submit(session, 0, new(Guid.NewGuid(), 0, "request", TestLlmSelection.Default),
        true, execution, null);
    Guid request = store.SessionExecutions.CreateNextRequest(identity)!.RequestId;
    StartingContext context = Context("wrong boundary", "developer") with { BoundaryId = Guid.NewGuid() };

    Assert.False(store.SessionExecutions.StartRequest(identity, request, context));
    Assert.Equal(1L, database.Scalar($"SELECT attempt FROM execution_requests WHERE request_id = '{request:D}';")); // raw-sql: rejected activation must not advance send provenance.
    Assert.Equal(0L, database.Scalar($"SELECT COUNT(*) FROM execution_messages WHERE request_id = '{request:D}' AND role = 0;")); // raw-sql: rejected activation places no main input.
    Assert.Null(store.StartingContexts.Read(session));
  }

  [Fact]
  public void SaveRejectsUnsupportedRolesAndNontextInstructions() {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;

    var unsupportedRole = new StartingContext(
        Array.AsReadOnly(new[] { new ChatMessage(ChatRole.User, "not an instruction") }),
        Array.AsReadOnly(Array.Empty<AIFunctionDeclaration>()));
    Assert.Throws<ArgumentException>(() => Save(database.Path, session, unsupportedRole));

    var nontextMessage = new ChatMessage(ChatRole.System, "text plus a function call");
    nontextMessage.Contents.Add(new FunctionCallContent("call", "tool", new Dictionary<string, object?>()));
    var nontextInstruction = new StartingContext(
        Array.AsReadOnly(new[] { nontextMessage }), Array.AsReadOnly(Array.Empty<AIFunctionDeclaration>()));
    Assert.Throws<ArgumentException>(() => Save(database.Path, session, nontextInstruction));
    Assert.Null(store.StartingContexts.Read(session));
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public void RejectedOrRolledBackRequestStartDoesNotSaveContext(bool failPlacement) {
    using var database = new TemporaryDatabase();
    using UrdStore store = TestStore.Open(database);
    Guid session = store.Sessions.CreatePrimary(Guid.NewGuid()).Id;
    Guid execution = Guid.NewGuid();
    var identity = new ExecutionIdentity(session, execution, 0);
    store.UserMessages.Submit(session, 0, new(Guid.NewGuid(), 0, "request", TestLlmSelection.Default),
        true, execution, null);
    Guid request = store.SessionExecutions.CreateNextRequest(identity)!.RequestId;
    StartingContext context = Context("system", "developer");
    if (failPlacement) {
      database.Execute("""
        CREATE TRIGGER fail_placement BEFORE INSERT ON execution_messages BEGIN
          SELECT RAISE(ABORT, 'placement failed');
        END;
        """);
      Assert.Throws<SqliteException>(() => store.SessionExecutions.StartRequest(identity, request, context));
    } else {
      store.SessionExecutions.RequestStop(session, execution, ownsExecution: true);
      Assert.False(store.SessionExecutions.StartRequest(identity, request, context));
    }
    Assert.Null(store.StartingContexts.Read(session));
  }

  private static StartingContext Context(string system, string developer, params AIFunctionDeclaration[] tools) => new(
      Array.AsReadOnly(new[] { new ChatMessage(ChatRole.System, system), new ChatMessage(new ChatRole("developer"), developer) }),
      Array.AsReadOnly(tools));

  private static AIFunctionDeclaration Tool(string name, string description, string schema) {
    using JsonDocument document = JsonDocument.Parse(schema);
    return AIFunctionFactory.CreateDeclaration(name, description, document.RootElement.Clone());
  }

  private static void Save(string databasePath, Guid session, StartingContext context, Guid boundaryId = default) {
    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
      DataSource = databasePath,
      Pooling = false
    }.ToString());
    connection.Open();
    using (SqliteCommand command = connection.CreateCommand()) {
      command.CommandText = "PRAGMA foreign_keys = ON;";
      command.ExecuteNonQuery();
    }
    using var database = new Database(connection);
    var storage = new StartingContextStorage(database);
    StartingContext snapshot = context with { BoundaryId = boundaryId };
    database.Write(transaction => {
      storage.Activate(transaction, session, snapshot);
      return true;
    });
  }
}
