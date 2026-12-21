using System.Text.Json;

namespace Urd.Core.Tools;

internal abstract class FileMutationTool<TChange>(FileMutationQueue files) : AgentTool {
  public sealed override ToolRelevance RelevantWhen => ToolRelevance.Always;
  internal sealed override BackgroundOption BackgroundOption => BackgroundOption.Ignored;
  internal sealed override ToolOutput CancelledBeforeStart => FileSaveResult.Interrupted;

  protected abstract TChange ParseChange(JsonElement arguments);
  protected abstract Task<FileSaveResult> ApplyAsync(
      string absolutePath, TChange change, CancellationToken cancellation);
  protected virtual string FailureMessage(Exception error) => error.Message;

  public sealed override async Task<ToolOutput> RunAsync(JsonElement arguments, ToolContext context, CancellationToken cancellation) {
    try {
      string path = ToolArguments.RequireString(arguments, "path");
      TChange change = ParseChange(arguments);
      string absolutePath = ToolPaths.Resolve(path, context.WorkingDirectory);
      // Enter before the first suspension so changes from one reply keep their order.
      return await files.RunMutationAsync(absolutePath,
          token => ApplyAsync(absolutePath, change, token), cancellation).ConfigureAwait(false);
    } catch (OperationCanceledException failure) when (cancellation.IsCancellationRequested && failure.CancellationToken == cancellation) {
      return FileSaveResult.Interrupted;
    } catch (Exception error) when (ToolFailures.IsExpected(error)) {
      return new ToolOutput($"{Name} failed: {FailureMessage(error)}", [], IsError: true);
    }
  }
}
