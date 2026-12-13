namespace Urd.Core.Tools;

internal readonly record struct ToolRuntime(ToolContext Context, CancellationToken Cancellation);

// A single validated invocation, never cached in the catalogue.
internal abstract class AgentTool<TArguments>(TArguments arguments, ToolRuntime runtime) {
  internal TArguments Arguments { get; } = arguments;
  internal ToolRuntime Runtime { get; } = runtime;
  internal abstract Task<ToolOutput> RunAsync();
}
