using System.Text;
using System.Text.Json;

namespace Urd.Core.Tools;

// Reads bounded text pages or processed images after preceding Urd mutations finish.
internal sealed class ReadTool : AgentTool {
  private readonly FileMutationQueue files;
  private readonly ReadDefinition definition;

  internal ReadTool(FileMutationQueue files) : this(files, ReadDefinition.Generic) { }

  private ReadTool(FileMutationQueue files, ReadDefinition definition) {
    this.files = files;
    this.definition = definition;
  }

  internal ReadTool Bind(ReadDefinition target) =>
    ReferenceEquals(definition, ReadDefinition.Generic) && !ReferenceEquals(definition, target)
      ? new ReadTool(files, target) : this;

  public override string Name => definition.Name;
  public override ToolRelevance RelevantWhen => ToolRelevance.Always;
  public override string Description => definition.Description;
  public override JsonElement ParametersSchema => definition.Schema;

  public override Task<ToolOutput> RunAsync(JsonElement arguments, ToolContext context, CancellationToken cancellation) {
    try {
      return ReadAsync(definition.Parse(arguments), context, cancellation);
    } catch (Exception error) when (ToolFailures.IsExpected(error)) {
      return Task.FromResult(new ToolOutput($"{definition.Name} failed: {error.Message}", [], IsError: true));
    }
  }

  private async Task<ToolOutput> ReadAsync(ReadInput input, ToolContext context, CancellationToken cancellation) {
    try {
      string absolutePath = ToolPaths.Resolve(input.Path, context.WorkingDirectory);
      // Admission precedes any I/O await, so reads observe earlier mutations in the reply.
      return await files.ReadAfterMutationsAsync(absolutePath,
        token => FileReader.ReadAsync(absolutePath, input.Offset, input.Limit, context.ModelAcceptsImages, token,
            input.ContinuationArgument), cancellation).ConfigureAwait(false);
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
}
