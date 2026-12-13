using System.Text.Json;

namespace Urd.Core.Tools;

// Common validation and delegation for family-facing file tool names.
internal abstract class FileToolVariant(AgentTool generic) : AgentTool {
  public override ToolRelevance RelevantWhen => generic.RelevantWhen;
  internal override ToolOutput? CancelledBeforeStart => generic.CancelledBeforeStart;
  internal override bool RequiresWorkingDirectory => generic.RequiresWorkingDirectory;
  internal override bool SupportsBackgroundOption => generic.SupportsBackgroundOption;
  internal override bool ForcesBackground(JsonElement arguments) => generic.ForcesBackground(arguments);

  public override Task<ToolOutput> RunAsync(JsonElement arguments, ToolContext context, CancellationToken cancellation) {
    try {
      Validate(arguments, ParametersSchema);
      return generic.RunAsync(Translate(arguments), context, cancellation);
    } catch (Exception error) when (ToolFailures.IsExpected(error)) {
      return Task.FromResult(new ToolOutput($"{Name} failed: {error.Message}", [], IsError: true));
    }
  }

  protected abstract JsonElement Translate(JsonElement arguments);

  internal static void Validate(JsonElement arguments, JsonElement schema) {
    if (arguments.ValueKind != JsonValueKind.Object)
      throw new ArgumentException("Arguments must be an object.");
    JsonElement properties = schema.GetProperty("properties");
    foreach (string name in arguments.EnumerateObject().Select(property => property.Name))
      if (!properties.TryGetProperty(name, out _))
        throw new ArgumentException($"Unsupported argument: {name}.");
  }
}
