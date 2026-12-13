using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Urd.Core.Providers;
using Urd.Core.Sessions;
using Urd.Core.Tools;

namespace Urd.Core.Execution;

internal enum ToolArgumentRejection { BackgroundOptionNotBoolean }

// Invokes one call using only the capabilities and model definitions supplied by its owner.
internal static class ToolInvoker {
  internal static async Task<LlmToolResult?> InvokeAsync(Guid requestId, LlmToolCall call,
      IReadOnlyList<AgentTool> allowedTools, IReadOnlyList<AIFunctionDeclaration> offeredDefinitions,
      string? workingDirectory, bool supportsImages, bool background, Func<bool> isInterrupted, CancellationToken cancellation,
      ContextStamp? contextStamp = null, Func<string, bool, HarnessToolContext>? createHarnessContext = null,
      Action<ToolOutput>? reportProgress = null, ActiveToolCalls.Call? activeCall = null,
      Action<Guid, ToolArgumentRejection>? reportRejection = null) {
    ToolOutput output;
    ExecutionOutcome? failure = null;
    try {
      AgentTool? tool = allowedTools.FirstOrDefault(tool =>
          string.Equals(tool.Name, call.Name, StringComparison.Ordinal));
      if (cancellation.IsCancellationRequested) {
        if (tool?.CancelledBeforeStart is { } cancelled)
          return new(call.CallId, ExecutionOutcome.Cancelled, cancelled);
        cancellation.ThrowIfCancellationRequested();
      }
      if (tool is null)
        throw new InvalidOperationException($"Unknown tool '{call.Name}'.");
      JsonElement arguments = ValidateOffer(tool, call, offeredDefinitions, requestId, reportRejection);
      if (tool is HarnessTool harnessTool) {
        HarnessToolContext context = createHarnessContext?.Invoke(call.CallId, background)
            ?? throw new InvalidOperationException("Harness tools require a session execution.");
        output = await harnessTool.RunAsync(arguments,
            context with { RequestId = requestId, BrowserContextStamp = contextStamp }, cancellation);
      } else {
        string directory = workingDirectory ?? (tool.RequiresWorkingDirectory
            ? throw new InvalidOperationException("The chat has no saved working folder.") : string.Empty);
        var context = new ToolContext(directory, requestId, call.CallId, supportsImages, reportProgress ?? (static _ => { })) {
          Background = background,
          LocalReader = tool is WebReadTool && workingDirectory is not null
              ? ResolveReader(allowedTools, offeredDefinitions) : LocalReader.None
        };
        output = await tool.RunAsync(arguments, context, cancellation);
      }
    } catch (OperationCanceledException exception) when (cancellation.IsCancellationRequested &&
        (activeCall is null || activeCall.IsOwnerStopping || exception.CancellationToken == cancellation)) {
      output = new ToolOutput("Tool execution was cancelled; effects may have occurred.", [], IsError: true) {
        CancellationObserved = exception.CancellationToken == cancellation
      };
      failure = ExecutionOutcome.Cancelled;
    } catch (Exception exception) when (exception is not ToolCleanupException) {
      output = new ToolOutput(exception.Message, [], IsError: true);
      failure = ExecutionOutcome.Failed;
    }

    // A file tool can confirm its own save even when Stop arrives before its result.
    if (output is FileSaveResult save) {
      activeCall?.SelectResult(cancellationObserved: false);
      ExecutionOutcome fileOutcome = save.IsError ? ExecutionOutcome.Cancelled : ExecutionOutcome.Completed;
      return new(call.CallId, fileOutcome, await ToolOutputLimit.ApplyAsync(save));
    }

    // A live interrupt checkpoints unresolved calls. Other stops still record an outcome.
    bool ownerStopping = activeCall?.IsOwnerStopping ?? cancellation.IsCancellationRequested;
    if (isInterrupted())
      return null;

    // Select an invocation result before encoding: a stop racing a normal return or failure
    // cannot turn it into a user-stopped result, and no stop is admitted during recording.
    if (activeCall?.SelectResult(output.CancellationObserved) is { } stopped)
      return new(call.CallId, ExecutionOutcome.Cancelled, stopped);

    ExecutionOutcome outcome = failure ?? (output.IsError ? ExecutionOutcome.Failed : ExecutionOutcome.Completed);
    if (ownerStopping || output is SubagentCancelledOutput)
      outcome = ExecutionOutcome.Cancelled;

    // Spill before pruning so the saved text is complete, including errors and mixed image results.
    // A spill failure is a recording fault, not a second tool error that hides the original result.
    ToolOutput limited = await ToolOutputLimit.ApplyAsync(output);
    if (ReferenceEquals(limited, output) && !ownerStopping)
      limited = ToolResultPruner.Prune(call.Name, call.Arguments, limited);
    return new(call.CallId, outcome, limited);
  }

  private static JsonElement ValidateOffer(AgentTool tool, LlmToolCall call,
      IReadOnlyList<AIFunctionDeclaration> offeredDefinitions, Guid requestId,
      Action<Guid, ToolArgumentRejection>? reportRejection) {
    AIFunctionDeclaration? offered = offeredDefinitions.FirstOrDefault(declaration =>
        string.Equals(declaration.Name, call.Name, StringComparison.Ordinal));
    if (offered is null)
      throw new InvalidOperationException($"Tool '{call.Name}' was not offered for this request.");
    if (!AgentToolDeclaration.Matches(tool, offered))
      throw new InvalidOperationException($"This session has an outdated definition of tool '{call.Name}'. Retrying won't help. " +
          "If you still need this tool, ask the user to compact the session to refresh its tool list.");
    return tool.SupportsBackgroundOption
        ? StripBackgroundOption(call.Arguments, requestId, reportRejection) : call.Arguments;
  }

  // A session may have a working directory but no usable reader in this request's selected tools.
  internal static LocalReader ResolveReader(IReadOnlyList<AgentTool> tools, IReadOnlyList<AIFunctionDeclaration> offered) {
    LocalReader reader = LocalReader.None;
    foreach (AgentTool tool in tools) {
      if (tool is not (ReadTool or BashTool)
          || !offered.Any(definition => definition.Name == tool.Name && AgentToolDeclaration.Matches(tool, definition)))
        continue;
      if (tool is BashTool)
        return LocalReader.Shell;
      reader = LocalReader.Lines;
    }
    return reader;
  }

  private static JsonElement StripBackgroundOption(JsonElement arguments, Guid requestId,
      Action<Guid, ToolArgumentRejection>? reportRejection) {
    if (!arguments.TryGetProperty("background", out JsonElement option))
      return arguments;
    if (option.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) {
      try {
        reportRejection?.Invoke(requestId, ToolArgumentRejection.BackgroundOptionNotBoolean);
      } catch (Exception) {
        // A broken observer must not replace the tool result.
      }
      throw new ArgumentException("The background option must be a boolean.", nameof(arguments));
    }
    JsonObject values = JsonNode.Parse(arguments.GetRawText())!.AsObject();
    values.Remove("background");
    return JsonSerializer.SerializeToElement(values);
  }
}
