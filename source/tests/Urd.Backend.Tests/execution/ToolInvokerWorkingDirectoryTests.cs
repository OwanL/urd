using System.Text.Json;
using Microsoft.Extensions.AI;
using Urd.Backend.Tests.Support;
using Urd.Core.Execution;
using Urd.Core.Providers;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Execution;

public sealed class ToolInvokerWorkingDirectoryTests {
  [Fact]
  public async Task ToolWithoutWorkingDirectoryRequirementRunsWithoutSavedFolder() {
    string? workingDirectory = null;
    var tool = new NoDirectoryTool((_, context, _) => {
      workingDirectory = context.WorkingDirectory;
      return Task.FromResult(new ToolOutput("ran", []));
    });

    LlmToolResult result = await InvokeAsync(tool, workingDirectory: null);

    Assert.Equal(ExecutionOutcome.Completed, result.Outcome);
    Assert.Equal(string.Empty, workingDirectory);
  }

  [Theory]
  [InlineData(ModelFamily.OpenAI)]
  [InlineData(ModelFamily.Anthropic)]
  [InlineData(ModelFamily.Google)]
  public void LocalFileAccessRequiresAnOfferedAndUsableReader(ModelFamily family) {
    var catalog = new ToolCatalog([new ReadTool(new FileMutationQueue())]);
    AgentTool reader = Assert.Single(catalog.ForFamily(family));
    AIFunctionDeclaration offered = AgentToolDeclaration.Create(reader);
    Assert.Equal(LocalReader.Lines, ToolInvoker.ResolveReader([reader], [offered]));
    Assert.Equal(LocalReader.None, ToolInvoker.ResolveReader([reader], []));
    Assert.Equal(LocalReader.None, ToolInvoker.ResolveReader([], [offered]));
    var stale = AIFunctionFactory.CreateDeclaration(reader.Name, "Old reader", offered.JsonSchema);
    Assert.Equal(LocalReader.None, ToolInvoker.ResolveReader([reader], [stale]));
  }

  [Fact]
  public async Task WorkingDirectoryIsRequiredByDefault() {
    bool invoked = false;
    var tool = new TestAgentTool("requires_folder", (_, _, _) => {
      invoked = true;
      return Task.FromResult(new ToolOutput("ran", []));
    });

    LlmToolResult result = await InvokeAsync(tool, workingDirectory: null);

    Assert.Equal(ExecutionOutcome.Failed, result.Outcome);
    Assert.Equal("The chat has no saved working folder.", result.Output.Text);
    Assert.False(invoked);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task StopBeforeFileToolInvocationConfirmsNothingWasSaved(bool offered) {
    var write = new GeminiWriteTool(new WriteTool(new FileMutationQueue()));
    var call = new LlmToolCall("call", write.Name, JsonSerializer.SerializeToElement(new { }));
    LlmToolResult? result = await ToolInvoker.InvokeAsync(Guid.NewGuid(), call, [write],
        offered ? [AgentToolDeclaration.Create(write)] : [],
        workingDirectory: null, supportsImages: false, background: false, static () => true, new CancellationToken(canceled: true));
    Assert.NotNull(result);
    Assert.Equal(ExecutionOutcome.Cancelled, result.Outcome);
    Assert.Equal("Interrupted. No file change was saved.", result.Output.Text);
  }

  private static async Task<LlmToolResult> InvokeAsync(AgentTool tool, string? workingDirectory) {
    var call = new LlmToolCall("call", tool.Name, JsonSerializer.SerializeToElement(new { }));
    return Assert.IsType<LlmToolResult>(await ToolInvoker.InvokeAsync(Guid.NewGuid(), call, [tool], [AgentToolDeclaration.Create(tool)],
        workingDirectory, supportsImages: false, background: false, static () => false, CancellationToken.None));
  }

  private sealed class NoDirectoryTool(
      Func<JsonElement, ToolContext, CancellationToken, Task<ToolOutput>> run) : AgentTool {
    private static readonly JsonElement schema = JsonSerializer.SerializeToElement(new { type = "object" });

    public override string Name => "optional_folder";
    public override ToolRelevance RelevantWhen => ToolRelevance.Always;
    public override string Description => "Test tool";
    public override JsonElement ParametersSchema => schema;
    internal override bool RequiresWorkingDirectory => false;

    public override Task<ToolOutput> RunAsync(JsonElement arguments, ToolContext context, CancellationToken cancellation) =>
        run(arguments, context, cancellation);
  }
}
