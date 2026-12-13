using Microsoft.Extensions.AI;

namespace Urd.Core.Providers;

// Borrows the provider pipeline; neither the model nor the selection holds a credential or a transport.
internal sealed class LlmModel(Provider provider, LlmSelection selection) {
  internal LlmSelection Selection { get; } = selection;

  internal IAsyncEnumerable<ChatResponseUpdate> StreamAsync(IEnumerable<ChatMessage> messages, ChatOptions options,
      CancellationToken cancellationToken) {
    if (options.ModelId != Selection.ModelId)
      throw new ArgumentException("The request must use the selected model.", nameof(options));
    return provider.StreamAsync(Selection.ModelApi, messages, options, cancellationToken);
  }
}
