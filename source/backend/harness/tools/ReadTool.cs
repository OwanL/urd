using System.Text.Json;

namespace Urd.Core.Tools;

// One shared definition and queue per catalogue binding; no invocation state.
internal sealed class ReadTool : AgentTool {
  private readonly FileMutationQueue files;
  private readonly ReadDefinition definition;

  internal ReadTool(FileMutationQueue files) : this(files, ReadDefinition.Generic) { }

  private ReadTool(FileMutationQueue files, ReadDefinition definition) {
    this.files = files;
    this.definition = definition;
  }

  internal ReadTool Bind(ReadDefinition target) =>
    ReferenceEquals(definition, ReadDefinition.Generic) && !ReferenceEquals(definition, target)
      ? new ReadTool(files, target) : this;

  internal override BackgroundOption BackgroundOption => BackgroundOption.Ignored;

  public override string Name => definition.Name;
  public override ToolRelevance RelevantWhen => ToolRelevance.Always;
  public override string Description => definition.Description;
  public override JsonElement ParametersSchema => definition.Schema;

  public override Task<ToolOutput> RunAsync(JsonElement arguments, ToolContext context, CancellationToken cancellation) {
    try {
      return CreateCall(arguments, context, cancellation).RunAsync();
    } catch (Exception error) when (ToolFailures.IsExpected(error)) {
      return Task.FromResult(new ToolOutput($"{definition.Name} failed: {error.Message}", [], IsError: true));
    }
  }

  internal ReadCall CreateCall(JsonElement arguments, ToolContext context, CancellationToken cancellation) =>
      new(definition.Parse(arguments), new(context, cancellation), files);
}
