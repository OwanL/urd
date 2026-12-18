using System.Text.Json;
using Urd.Core.Sessions;

namespace Urd.Core.Tools;

// Asks one live agent a question and settles with its answer. The recipient is an exact final
// title from list_agents, or the parent alias. With wake false the ask runs in the background
// and may never be answered; with wake true it blocks unless background is requested.
internal sealed class AskAgentTool : HarnessTool {
  public override string Name => "ask_agent";
  public override ToolRelevance RelevantWhen => ToolRelevance.Always;
  public override string Description =>
      "Use when you need information, clarification or a decision from another agent to proceed, " +
      "or to challenge an assumption that could materially affect their work. " +
      "Do not use for routine updates, status checks or reminders.";
  public override JsonElement ParametersSchema { get; } = ToolSchema.Parse("""
    {
      "type": "object",
      "properties": {
        "recipient": { "type": "string", "description": "The agent's exact final title, or 'parent'." },
        "prompt": { "type": "string" },
        "wake": { "type": "boolean", "description": "Whether the question should wake the recipient. False sends an opportunistic background ask that may never be answered." }
      },
      "required": ["recipient", "prompt"],
      "additionalProperties": false
    }
    """);

  // wake false can never block the caller, so the ask is claimed as background work before any
  // scheduling decision strips the generic background option.
  internal override bool ForcesBackground(JsonElement arguments) =>
      arguments.TryGetProperty("wake", out JsonElement wake) && wake.ValueKind == JsonValueKind.False;

  public override async Task<ToolOutput> RunAsync(JsonElement arguments, HarnessToolContext context, CancellationToken cancellation) {
    string recipient = ReadRecipient(arguments);
    string prompt = ToolArguments.RequireString(arguments, "prompt");
    // Unlike omission, an explicit null is rejected: the default wakes, and waking starts the recipient.
    if (arguments.TryGetProperty("wake", out JsonElement wakeValue) && wakeValue.ValueKind is JsonValueKind.Null)
      throw new ArgumentException("wake must be a boolean.");
    bool wake = ToolArguments.OptionalBool(arguments, "wake", true);
    AgentQuestionResult result = await context.Sessions.AskAgentAsync(context, recipient, prompt, wake, cancellation);
    return result.Error is { } error
        ? new ToolOutput(error, [], IsError: true)
        : new ToolOutput(result.Answer ?? "The question was answered without an answer.", []);
  }

  private static string ReadRecipient(JsonElement arguments) {
    if (!arguments.TryGetProperty("recipient_name", out _))
      return ToolArguments.RequireString(arguments, "recipient");

    string alias = ToolArguments.RequireString(arguments, "recipient_name");
    if (arguments.TryGetProperty("recipient", out _) && ToolArguments.RequireString(arguments, "recipient") != alias)
      throw new ArgumentException("recipient and recipient_name disagree. Supply only recipient.");
    return alias;
  }
}
