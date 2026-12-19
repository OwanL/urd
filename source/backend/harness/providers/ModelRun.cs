using Microsoft.Extensions.AI;

namespace Urd.Core.Providers;

// One execution. Bind lazily after request preparation, never during session admission.
internal sealed class ModelRun(LlmSelection selection, Func<LlmSelection, LlmModel> getModel,
    ModelConversation conversation) : IDisposable {
  private readonly ResponsesSocketRun? socket = conversation.OpenTransport(selection);
  private LlmModel? model;

  internal LlmModel Model => model ??= getModel(selection);

  internal LlmModel Resolve(LlmSelection candidate) => candidate == selection ? Model : getModel(candidate);

  internal void AttachMainRequest(ChatOptions options, Guid sessionId, Func<DateTimeOffset?, Task> publishRetry) {
    var properties = options.AdditionalProperties ??= new();
    properties[ModelConversation.SessionIdProperty] = sessionId;
    properties[ProviderRequests.RateLimitStatusProperty] = publishRetry;
    if (socket is not null)
      properties[ResponsesSocketRun.PropertyName] = socket;
  }

  internal void ResetContinuity() => socket?.RetireConnection();

  public void Dispose() => socket?.Dispose();
}
