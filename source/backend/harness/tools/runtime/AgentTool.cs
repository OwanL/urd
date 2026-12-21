using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Urd.Core.Tools;

// One model-facing tool name and the implementation that interprets its raw arguments.
#pragma warning disable S1694 // Owner-approved tool base shape; not a public interface contract.
internal abstract class AgentTool {
  public abstract string Name { get; }
  public abstract ToolRelevance RelevantWhen { get; }
  public abstract string Description { get; }
  public abstract JsonElement ParametersSchema { get; }

  // A known result when cancellation prevents invocation, before checking the offer.
  internal virtual ToolOutput? CancelledBeforeStart => null;

  // Whether invocation needs the chat's saved working folder. Tools that do not use it can run
  // when no folder was configured.
  internal virtual bool RequiresWorkingDirectory => true;

  // Whether the tool's own arguments force a background invocation. This is decided before the
  // durable claim; an ask with wake false runs in the background because its answer may arrive
  // only opportunistically.
  internal virtual bool ForcesBackground(JsonElement arguments) => false;
  internal virtual BackgroundOption BackgroundOption => BackgroundOption.Enabled;

  public abstract Task<ToolOutput> RunAsync(
    JsonElement arguments, ToolContext context, CancellationToken cancellation);
}
#pragma warning restore S1694

// Ignored still exposes and validates the boolean; None leaves the tool's own arguments untouched.
internal enum BackgroundOption { Enabled, Ignored, None }

// Invocation identity and chat defaults; the working directory is not a sandbox.
internal sealed record ToolContext(
  string WorkingDirectory, Guid RequestId, string CallId,
  bool ModelAcceptsImages, Action<ToolOutput> ReportProgress) {
  internal bool Background { get; init; }
  internal LocalReader LocalReader { get; init; }
}

internal enum LocalReader { None, Lines, Shell }

// A tool's text and optional images, with structured detail retained for consumers.
internal record ToolOutput(
  string Text, IReadOnlyList<DataContent> Images,
  JsonElement? Details = null, bool IsError = false, ToolOutputSpill? Spill = null) {
  // For a tool that returns after cooperatively cancelling instead of throwing. Not stored.
  internal bool CancellationObserved { get; init; }
}

// Internal display boundaries for an already saved complete output, independent of tool details.
internal sealed record ToolOutputSpill(string Path, bool Tail = false, int PreviewStart = 0,
    int? PreviewEnd = null, string Suffix = "");
