using System.Text.Json;

namespace Urd.Core.Tools;

// Runs one finite shell call; a completed shell may leave servers owned by the chat.
internal sealed class BashTool(IChatProcesses processes, IReadOnlyDictionary<string, string> environment) : AgentTool {
  public override string Name => "bash";
  public override ToolRelevance RelevantWhen => ToolRelevance.Always;
  public override string Description => $"""
    Run a {(OperatingSystem.IsWindows() ? "Git Bash" : "Bash")} command in the working directory, including directory listings and scoped file searches.
    Commands time out after {BashCommand.DefaultTimeoutSeconds} seconds by default. For longer commands, set timeoutSeconds (maximum {BashCommand.MaximumTimeoutSeconds}).
    Long output is truncated and saved to a temp file.
    """;
  public override JsonElement ParametersSchema => schema;

  private static readonly JsonElement schema = ToolSchema.Parse($$"""
    {
      "type": "object",
      "properties": {
        "command": { "type": "string", "description": "Bash command to execute" },
        "workdir": {
          "type": "string", "minLength": 1,
          "description": "Working directory for this call only, absolute or relative to the chat's saved directory."
        },
        "timeoutSeconds": {
          "type": "number", "description": "Wall-clock limit in seconds, not milliseconds (default {{BashCommand.DefaultTimeoutSeconds}})",
          "exclusiveMinimum": 0, "maximum": {{BashCommand.MaximumTimeoutSeconds}}
        }
      },
      "required": ["command"]
    }
    """);

  // Match only known model-facing schemas, including the shared background option.
  private static readonly JsonElement beforeWorkdirSchema = ToolSchema.Parse("""
    {
      "type": "object",
      "properties": {
        "command": { "type": "string", "description": "Bash command to execute" },
        "timeoutSeconds": {
          "type": "number", "description": "Wall-clock limit in seconds, not milliseconds (default 120)",
          "exclusiveMinimum": 0, "maximum": 3600
        },
        "background": { "type": "boolean", "description": "Run in the background and deliver the result separately; omitted or false waits for the result." }
      },
      "required": ["command"]
    }
    """);

  private static readonly JsonElement legacyTimeoutSchema = ToolSchema.Parse("""
    {
      "type": "object",
      "properties": {
        "command": { "type": "string", "description": "Bash command to execute" },
        "timeout": { "type": "number", "description": "Wall-clock timeout in seconds (defaults to 120)", "exclusiveMinimum": 0 },
        "background": { "type": "boolean", "description": "Run in the background and deliver the result separately; omitted or false waits for the result." }
      },
      "required": ["command"]
    }
    """);

  internal static bool HasPreviousSchema(JsonElement saved) =>
      JsonElement.DeepEquals(saved, beforeWorkdirSchema) || JsonElement.DeepEquals(saved, legacyTimeoutSchema);

  private readonly BashCommand command = new(processes, environment);

  public override Task<ToolOutput> RunAsync(JsonElement arguments, ToolContext context, CancellationToken cancellation) =>
      command.RunAsync(arguments, context, cancellation);
}
