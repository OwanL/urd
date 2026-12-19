using System.ClientModel.Primitives;

namespace Urd.Core.Providers;

// Attach only to keyed OpenRouter discovery. Never fall back to the public directory.
internal sealed class OpenRouterUserModelsPolicy : PipelinePolicy {
  public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex) {
    UseUserListing(message);
    ProcessNext(message, pipeline, currentIndex);
  }

  public override ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex) {
    UseUserListing(message);
    return ProcessNextAsync(message, pipeline, currentIndex);
  }

  private static void UseUserListing(PipelineMessage message) =>
      message.Request.Uri = new Uri(message.Request.Uri!, "models/user");
}
