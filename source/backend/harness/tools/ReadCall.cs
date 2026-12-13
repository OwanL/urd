using System.Text;

namespace Urd.Core.Tools;

internal sealed class ReadCall(ReadInput arguments, ToolRuntime runtime, FileMutationQueue files)
    : AgentTool<ReadInput>(arguments, runtime) {
  private string absolutePath = string.Empty;

  internal override async Task<ToolOutput> RunAsync() {
    CancellationToken cancellation = Runtime.Cancellation;
    try {
      absolutePath = ToolPaths.Resolve(Arguments.Path, Runtime.Context.WorkingDirectory);
      // Admission precedes any I/O await, so reads observe earlier mutations in the reply.
      return await files.ReadAfterMutationsAsync(absolutePath, ReadAsync, cancellation).ConfigureAwait(false);
    } catch (OperationCanceledException failure) {
      return new ToolOutput("read cancelled.", [], IsError: true) {
        CancellationObserved = cancellation.IsCancellationRequested && failure.CancellationToken == cancellation
      };
    } catch (DecoderFallbackException) {
      return new ToolOutput("read failed: file is not valid UTF-8 text or a supported image. Use bash for binary inspection.", [], IsError: true);
    } catch (Exception error) when (ToolFailures.IsExpected(error)) {
      return new ToolOutput($"read failed: {error.Message}", [], IsError: true);
    }
  }

  private Task<ToolOutput> ReadAsync(CancellationToken cancellation) =>
      FileReader.ReadAsync(absolutePath, Arguments.Offset, Arguments.Limit, Runtime.Context.ModelAcceptsImages,
          cancellation, Arguments.ContinuationArgument);
}
