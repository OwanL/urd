using System.Text.Json;

namespace Urd.Core.Tools;

// Runs one finite shell call; a completed shell may leave servers owned by the chat.
internal sealed class BashTool(IChatProcesses processes, IReadOnlyDictionary<string, string> environment) : AgentTool {
  public override string Name => "bash";
  public override ToolRelevance RelevantWhen => ToolRelevance.Always;
  public override string Description => $"""
    Run a {(OperatingSystem.IsWindows() ? "Git Bash" : "Bash")} command in the working directory, including directory listings and scoped file searches.
    Commands time out after {BashCommand.DefaultTimeoutSeconds} seconds by default. Set timeout explicitly for builds, tests or other commands expected to take longer.
    Long output is truncated and saved to a temp file.
    """;
  public override JsonElement ParametersSchema => schema;

  private static readonly JsonElement schema = ToolSchema.Parse($$"""
    {
      "type": "object",
      "properties": {
        "command": { "type": "string", "description": "Bash command to execute" },
        "timeout": { "type": "number", "description": "Wall-clock timeout in seconds (defaults to {{BashCommand.DefaultTimeoutSeconds}})", "exclusiveMinimum": 0 }
      },
      "required": ["command"]
    }
    """);
  private readonly BashCommand command = new(processes, environment);

  public override Task<ToolOutput> RunAsync(JsonElement arguments, ToolContext context, CancellationToken cancellation) =>
      command.RunAsync(arguments, context, cancellation);
}
