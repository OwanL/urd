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
  public async Task RestoresOnlyKnownPreviousToolDeclarations() {
    await using var browser = new WebBrowser();
    var pending = new PendingToolCalls();
    AgentTool[] tools = [new ListPendingCallsTool(pending), new CancelPendingCallsTool(pending),
      new AskAgentTool(), new WebReadTool(browser), new WebSearchTool(browser)];
    var catalog = new ToolCatalog(tools);
    foreach (AgentTool tool in tools) {
      var previous = PreviousToolDeclarations.For(tool)!;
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

  private sealed class TestTool(string name) : AgentTool {
    public override string Name => name;
    public override string Description => "Catalog fixture";
    public override ToolRelevance RelevantWhen => ToolRelevance.Always;
    public override JsonElement ParametersSchema => JsonSerializer.SerializeToElement(new { type = "object" });
    public override Task<ToolOutput> RunAsync(JsonElement arguments, ToolContext context, CancellationToken cancellation) =>
      Task.FromResult(new ToolOutput("unused", []));
  }
}
