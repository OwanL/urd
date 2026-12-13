using Urd.Core.Providers;

namespace Urd.Core.Tools;

// Adapt only the built-in file tools; other tools retain their identity and behavior.
internal static class FileToolVariants {
  internal static AgentTool For(AgentTool generic, ModelFamily family) => (generic, family) switch {
    (ReadTool read, ModelFamily.Anthropic) => read.Bind(ReadDefinition.Anthropic),
    (WriteTool, ModelFamily.Anthropic) => new ClaudeWriteTool(generic),
    (EditTool, ModelFamily.Anthropic) => new ClaudeEditTool(generic),
    (ReadTool read, ModelFamily.Google) => read.Bind(ReadDefinition.Google),
    (WriteTool, ModelFamily.Google) => new GeminiWriteTool(generic),
    (EditTool, ModelFamily.Google) => new GeminiReplaceTool(generic),
    _ => generic
  };
}
