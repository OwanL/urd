using System.Text.Json;

namespace Urd.Core.Tools;

internal sealed class SubagentTool : HarnessTool {
  internal const string ToolName = "subagent";

  public override string Name => ToolName;
  public override ToolRelevance RelevantWhen => ToolRelevance.Always;
  public override string Description => "Delegate a self-contained task to a fresh agent and return its final report.";
  public override JsonElement ParametersSchema { get; } = ToolSchema.Parse("""
    {
      "type": "object",
      "properties": {
        "bucket": { "type": "string", "enum": ["small", "medium", "large"], "description": "Pick the smallest bucket sufficient: cost and latency grow with tier. small: bounded, well-defined work; medium: substantial judgment across interacting concerns; large: difficult reasoning, diagnosis or design." },
        "includeUserInput": { "type": "boolean", "description": "Include the parent’s human messages and answered ask_user exchanges as quoted history. Attached human images are included when the receiving model supports images. Defaults to false." },
        "task": { "type": "string" }
      },
      "required": ["bucket", "task"],
      "additionalProperties": false
    }
    """);

  public override async Task<ToolOutput> RunAsync(JsonElement arguments, HarnessToolContext context, CancellationToken cancellation) {
    string bucket = ToolArguments.RequireString(arguments, "bucket");
    bool includeUserInput = arguments.TryGetProperty("includeUserInput", out _) && ToolArguments.RequireBool(arguments, "includeUserInput");
    string task = ToolArguments.RequireString(arguments, "task");
    SubagentRunResult result = await context.Sessions.RunSubagentAsync(context, new(bucket, includeUserInput, task), cancellation);
    return FormatReport(result);
  }

  internal static ToolOutput FormatReport(SubagentRunResult result) => result switch {
    { Cancelled: true, Error: { } error } => new SubagentCancelledOutput(error, result.OwnerCancelled),
    { Error: { } error } => new ToolOutput(error, [], IsError: true),
    _ => new(result.Report ?? "The subagent task produced no report.", [], IsError: result.Report is null)
  };
}
