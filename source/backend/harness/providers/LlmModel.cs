using Microsoft.Extensions.AI;

namespace Urd.Core.Providers;

// Borrows the provider pipeline; neither the model nor the selection holds a credential or a transport.
internal sealed class LlmModel(Provider provider, LlmSelection selection) {
  private readonly IChatClient? borrowed;

  internal LlmModel(LlmSelection selection, IChatClient client) : this(default, selection) => borrowed = client;

  internal static Func<LlmSelection, LlmModel> Borrow(Func<ProviderConnection, IChatClient> createChatClient) {
    ArgumentNullException.ThrowIfNull(createChatClient);
    return selection => new(selection, createChatClient(selection.Connection));
  }

  internal ChatOptions CreateSummaryOptions(int outputLimit) {
    ChatOptions options = Selection.CreateChatOptions();
    // ChatGPT's subscription endpoint rejects max_output_tokens.
    if (Selection.Connection.Route != ProviderRoute.ChatGpt)
      options.MaxOutputTokens = outputLimit;
    options.Tools = [];
    return options;
  }

  internal Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions options,
      CancellationToken cancellationToken) {
    if (borrowed is not null)
      return borrowed.GetResponseAsync(messages, options, cancellationToken);
    (options.AdditionalProperties ??= new())[ProviderRequests.RetractPartialResponseProperty] = true;
    return CollectAsync(StreamAsync(messages, options, cancellationToken), cancellationToken);
  }

  internal static async Task<ChatResponse> CollectAsync(IAsyncEnumerable<ChatResponseUpdate> stream,
      CancellationToken cancellationToken) {
    var updates = new List<ChatResponseUpdate>();
    await foreach (ChatResponseUpdate update in stream) {
      if (ProviderRequests.IsResponseRetraction(update))
        updates.Clear();
      else
        updates.Add(update);
    }
    return await updates.ToAsyncEnumerable().ToChatResponseAsync(cancellationToken);
  }

  internal LlmSelection Selection { get; } = selection;

  internal IAsyncEnumerable<ChatResponseUpdate> StreamAsync(IEnumerable<ChatMessage> messages, ChatOptions options,
      CancellationToken cancellationToken) {
    if (borrowed is not null)
      return borrowed.GetStreamingResponseAsync(messages, options, cancellationToken);
    if (options.ModelId != Selection.ModelId)
      throw new ArgumentException("The request must use the selected model.", nameof(options));
    return provider.StreamAsync(Selection.ModelApi, messages, options, cancellationToken);
  }
}
