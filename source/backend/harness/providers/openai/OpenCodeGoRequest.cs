using System.ClientModel.Primitives;

namespace Urd.Core.Providers;

// Go uses its own subscription base for discovery and usage, not the pay-as-you-go gateway.
internal sealed class OpenCodeGoRequest(string? orgId, Guid? sessionId = null) : PipelinePolicy {
  internal static readonly Uri InferenceEndpoint = new("https://opencode.ai/inference/go/openai/v1/");
  internal static readonly Uri AccountEndpoint = new("https://opencode.ai/inference/go/v1/");
  internal static readonly string UserAgent = $"Urd/{typeof(OpenCodeGoRequest).Assembly.GetName().Version!.ToString(3)}";

  public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex) {
    ApplyHeaders(message);
    ProcessNext(message, pipeline, currentIndex);
  }

  public override ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex) {
    ApplyHeaders(message);
    return ProcessNextAsync(message, pipeline, currentIndex);
  }

  private void ApplyHeaders(PipelineMessage message) {
    message.Request.Headers.Set("User-Agent", UserAgent);
    if (orgId is not null)
      message.Request.Headers.Set("x-org-id", orgId);
    if (sessionId is { } id)
      message.Request.Headers.Set("x-opencode-session", $"ses_{id:N}");
  }
}
