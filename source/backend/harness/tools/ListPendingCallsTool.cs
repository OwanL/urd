using System.Text.Json;

namespace Urd.Core.Tools;

internal sealed class ListPendingCallsTool(PendingToolCalls pending) : AgentTool {
  internal override bool RequiresWorkingDirectory => false;

  public override string Name => "list_pending_calls";
  public override ToolRelevance RelevantWhen => ToolRelevance.Always;
  public override string Description => """
    List pending tool calls, including their identities, start times and cancellation-request status.
    Use only when knowing what is pending affects your next action and you cannot tell from the calls and results already in context.
    Do not poll for results. If there is no other work to do, end your reply without a final summary; Urd resumes you when a result arrives.
    """;
  public override JsonElement ParametersSchema { get; } = ToolSchema.Parse("""
    {
      "type": "object",
      "properties": {},
      "additionalProperties": false
    }
    """);

  public override Task<ToolOutput> RunAsync(JsonElement arguments, ToolContext context, CancellationToken cancellation) {
    JsonElement calls = JsonSerializer.SerializeToElement(pending.List(), JsonSerializerOptions.Web);
    return Task.FromResult(new ToolOutput(calls.GetRawText(), [], calls));
  }
}
