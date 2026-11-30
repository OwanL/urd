using Microsoft.Extensions.AI;

namespace Urd.Core.Providers;

// A borrowed connection binding, not an agent/session or a credential-bearing SDK client.
internal sealed class ProviderChatClient(ProviderRequests requests, ProviderConnection connection, LlmApi? modelApi) : IChatClient {
  private bool disposed;

  public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
      CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(options);
    ChatOptions prepared = options.Clone();
    prepared.AdditionalProperties = prepared.AdditionalProperties is null ? new() : new(prepared.AdditionalProperties);
    prepared.AdditionalProperties[ProviderRequests.RetractPartialResponseProperty] = true;
    return CollectAsync();

    async Task<ChatResponse> CollectAsync() {
      var updates = new List<ChatResponseUpdate>();
      await foreach (ChatResponseUpdate update in GetStreamingResponseAsync(messages, prepared, cancellationToken)) {
        if (ProviderRequests.IsResponseRetraction(update))
          updates.Clear();
        else
          updates.Add(update);
      }
      return await updates.ToAsyncEnumerable().ToChatResponseAsync(cancellationToken);
    }
  }

  public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
      ChatOptions? options = null, CancellationToken cancellationToken = default) {
    ObjectDisposedException.ThrowIf(disposed, this);
    ArgumentNullException.ThrowIfNull(messages);
    ArgumentNullException.ThrowIfNull(options);
    return requests.GetStreamingResponseAsync(connection, modelApi, messages, options, cancellationToken);
  }

  public object? GetService(Type serviceType, object? serviceKey = null) {
    ArgumentNullException.ThrowIfNull(serviceType);
    ObjectDisposedException.ThrowIf(disposed, this);
    if (serviceKey is not null) return null;
    if (serviceType == typeof(ChatClientMetadata))
      return new ChatClientMetadata(connection.Route.ToString(), connection.Endpoint);
    return serviceType.IsInstanceOfType(this) ? this : null;
  }

  // The manager owns requests and transport; disposing this view does not cancel another consumer.
  public void Dispose() => disposed = true;
}
