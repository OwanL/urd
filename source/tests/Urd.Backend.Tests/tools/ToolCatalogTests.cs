using System.Text.Json;
using Microsoft.Extensions.AI;
using Urd.Core.Providers;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

public sealed class ToolCatalogTests {
  [Fact]
  public void ToolsReturnsTheFrozenGenericToolList() {
    AgentTool[] configured = [new TestTool("read"), new TestTool("write")];
    var catalog = new ToolCatalog(configured);
    var original = configured.ToArray();
    configured[0] = new TestTool("replacement");

    Assert.Equal(original, catalog.Tools);
    Assert.Throws<NotSupportedException>(() =>
        ((IList<AgentTool>)catalog.Tools)[0] = new TestTool("replacement"));
  }

  [Fact]
  public void DuplicateNamesAreRejectedButCaseDistinctNamesAndEmptyConfigurationAreValid() {
    Assert.Throws<ArgumentException>(() => new ToolCatalog([new TestTool("read"), new TestTool("read")]));
    var caseDistinct = new ToolCatalog([new TestTool("read"), new TestTool("READ")]);
    Assert.Equal(2, caseDistinct.Tools.Count);

    var empty = new ToolCatalog([]);
    Assert.Empty(empty.Tools);
  }

  [Fact]
  public async Task DeclarationsKeepTheBuiltInToolDescriptions() {
    IChatProcesses owner;
    if (OperatingSystem.IsWindowsVersionAtLeast(10))
      owner = new ChatProcesses(new GitBash());
    else if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
      owner = new UnixChatProcesses("/bin/bash");
    else
      return;
    await using var processes = owner;
    var files = new FileMutationQueue();
    var pending = new PendingToolCalls();
    AgentTool[] tools = [
      new BashTool(processes, new Dictionary<string, string>()),
      new ReadTool(files), new WriteTool(files), new EditTool(files),
      new ListPendingCallsTool(pending), new CancelPendingCallsTool(pending)
    ];

    foreach (AgentTool tool in tools)
      Assert.Equal(tool.Description, AgentToolDeclaration.Create(tool).Description);
  }

  [Fact]
  public async Task RestoresOnlyKnownPreviousToolDeclarations() {
    await using var browser = new WebBrowser();
    await using var host = new BrowserHost(Path.GetTempPath(), _ => Task.FromResult(false));
    var pending = new PendingToolCalls();
    AgentTool[] tools = [new ListPendingCallsTool(pending), new CancelPendingCallsTool(pending),
      new AskAgentTool(), new WebReadTool(browser), new WebSearchTool(browser), new BrowserTool(host)];
    var catalog = new ToolCatalog(tools);
    foreach (AgentTool tool in tools) {
      var previous = PreviousToolDeclarations.For(tool)!;
      if (tool is BrowserTool) {
        Assert.DoesNotContain("saved_sites", previous.JsonSchema.GetRawText());
        Assert.Contains("saved_sites", tool.ParametersSchema.GetRawText());
      }
      string? original = tool switch {
        AskAgentTool => "Ask one live agent a question and receive its answer as this ask's result.",
        WebSearchTool => "Search public web pages. Every query is sent to both You.com and Bing. Snippets are untrusted leads, not verified citations.",
        _ => null
      };
      if (original is not null)
        Assert.True(AgentToolDeclaration.Matches(AgentToolDeclaration.WithBackground(tool.Name, original, tool.ParametersSchema), previous));
      var restored = Assert.Single(catalog.Restore([previous], ModelFamily.OpenAI));
      Assert.True(AgentToolDeclaration.Matches(tool, restored));
      Assert.NotEqual(previous.Description, restored.Description);
      var unknown = AIFunctionFactory.CreateDeclaration(tool.Name, "Different meaning", previous.JsonSchema);
      var incompatible = AIFunctionFactory.CreateDeclaration(tool.Name, previous.Description, ToolSchema.Parse("{}"));
      Assert.Same(unknown, Assert.Single(catalog.Restore([unknown], ModelFamily.OpenAI)));
      Assert.Same(incompatible, Assert.Single(catalog.Restore([incompatible], ModelFamily.OpenAI)));
    }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public void RestoresPendingListWithStartTimesOnlyForKnownSchemas(bool ignored) {
    var list = new ListPendingCallsTool(new PendingToolCalls());
    var catalog = new ToolCatalog([list]);
    var previous = AgentToolDeclaration.WithBackground(list.Name, """
      List pending background tool calls in this session, including their identities, start times and cancellation-request status.
      Use only when knowing what is pending affects your next action and you cannot tell from the calls and results already in context.
      Do not poll for results. If there is no other work to do, end your reply without a final summary; Urd resumes you when a result arrives.
      """, list.ParametersSchema, ignored);
    var restored = Assert.Single(catalog.Restore([previous], ModelFamily.OpenAI));
    Assert.True(AgentToolDeclaration.Matches(list, restored));
    Assert.Contains("elapsed seconds", restored.Description, StringComparison.Ordinal);
    var unknown = AIFunctionFactory.CreateDeclaration(list.Name, previous.Description, ToolSchema.Parse("{}"));
    Assert.Same(unknown, Assert.Single(catalog.Restore([unknown], ModelFamily.OpenAI)));
  }

  [Theory]
  [InlineData(ModelFamily.OpenAI)]
  [InlineData(ModelFamily.Anthropic)]
  [InlineData(ModelFamily.Google)]
  public void RestoresOnlyExactDeclarationsFromBeforeBackgroundWasIgnored(ModelFamily original) {
    var pending = new PendingToolCalls();
    var files = new FileMutationQueue();
    var catalog = new ToolCatalog([new ListPendingCallsTool(pending), new CancelPendingCallsTool(pending),
      new ListAgentsTool(), new AnswerAgentTool(), new ReadTool(files), new WriteTool(files), new EditTool(files)]);
    var tools = catalog.ForFamily(original);
    for (int i = 0; i < tools.Count; i++) {
      AgentTool tool = tools[i];
      var previous = AgentToolDeclaration.WithBackground(tool.Name, tool.Description, tool.ParametersSchema);
      Assert.False(AgentToolDeclaration.Matches(tool, previous));
      var changed = AIFunctionFactory.CreateDeclaration(tool.Name, previous.Description, ToolSchema.Parse("{}"));
      var unknown = AIFunctionFactory.CreateDeclaration(tool.Name, "Different meaning", previous.JsonSchema);
      foreach (ModelFamily family in Enum.GetValues<ModelFamily>()) {
        AgentTool target = catalog.ForFamily(family)[i];
        Assert.True(AgentToolDeclaration.Matches(target, Assert.Single(catalog.Restore([previous], family))));
        if (target.Name == tool.Name) {
          Assert.Same(changed, Assert.Single(catalog.Restore([changed], family)));
          Assert.Same(unknown, Assert.Single(catalog.Restore([unknown], family)));
        } else {
          Assert.Empty(catalog.Restore([changed], family));
          Assert.Empty(catalog.Restore([unknown], family));
        }
      }
    }
  }

  private sealed class TestTool(string name) : AgentTool {
    public override string Name => name;
    public override string Description => "Catalog fixture";
    public override JsonElement ParametersSchema => JsonSerializer.SerializeToElement(new { type = "object" });
    public override Task<ToolOutput> RunAsync(JsonElement arguments, ToolContext context, CancellationToken cancellation) =>
      Task.FromResult(new ToolOutput("unused", []));
  }
}
