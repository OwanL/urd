using Microsoft.Extensions.AI;
using Urd.Core.Providers;
using Urd.Core.Storage;

namespace Urd.Core.Usage;

// Preserve EOF separately from disposal: callers may flush output before joining provider cleanup.
internal sealed class UsageStream(
    Func<CancellationToken, (IAsyncEnumerator<ChatResponseUpdate> Updates, UsageObservation Observation)> start)
    : IAsyncEnumerable<ChatResponseUpdate> {
  internal static UsageStream Observe(Func<Guid, CancellationToken, IAsyncEnumerator<ChatResponseUpdate>> stream,
      UsageStorage storage, ProviderConnection connection, IReadOnlyList<ChatMessage> input, ChatOptions options,
      UsageContext context, ModelPriceCatalog? prices = null, PromptCacheCapture? promptCache = null,
      ProviderModelCatalog? catalog = null) {
    string model = options.ModelId ?? throw new ArgumentException("A model ID is required.", nameof(options));
    return new(token => {
      token.ThrowIfCancellationRequested();
      var observation = new UsageObservation(storage, connection, model, context, input, options, prices, promptCache, catalog);
      try {
        return (stream(observation.Id, token), observation);
      } catch {
        observation.Finish();
        throw;
      }
    });
  }

  // Keep internal accounting metadata out of model options without mutating the caller's settings.
  internal static ChatOptions PrepareOptions(ChatOptions? options, out UsageContext context) {
    ChatOptions prepared = options?.Clone() ?? new();
    if (options?.AdditionalProperties is { } properties)
      prepared.AdditionalProperties = new(properties);
    if (prepared.AdditionalProperties is { } copied && copied.TryGetValue(UsageContext.PropertyName, out object? value)) {
      copied.Remove(UsageContext.PropertyName);
      context = value as UsageContext ?? throw new ArgumentException("A usage context is required.", nameof(options));
    } else {
      context = new(null, null, UsageContext.DefaultPurpose);
    }
    return prepared;
  }

  public IAsyncEnumerator<ChatResponseUpdate> GetAsyncEnumerator(CancellationToken cancellationToken = default) {
    var (updates, observation) = start(cancellationToken);
    return new Enumerator(updates, observation);
  }

  private sealed class Enumerator(IAsyncEnumerator<ChatResponseUpdate> updates, UsageObservation observation)
      : IAsyncEnumerator<ChatResponseUpdate> {
    private ChatResponseUpdate? snapshot, finish;

    public ChatResponseUpdate Current { get; private set; } = null!;

    public async ValueTask<bool> MoveNextAsync() {
      if (finish is not null) {
        Current = finish;
        finish = null;
        return true;
      }

      while (await updates.MoveNextAsync()) {
        ChatResponseUpdate update = updates.Current;
        observation.Append(update);
        // Only dedicated snapshot updates are replaceable. Keep progress, deltas and mixed
        // updates visible immediately, and observe every original update before filtering.
        if (UsageReport.Read(update) is { IsSnapshot: true } && update.FinishReason is null &&
            update.Contents.Count > 0 && update.Contents.All(content => content is UsageContent)) {
          snapshot = update;
          continue;
        }
        if (update.FinishReason is not null && snapshot is not null) {
          // The native adapter publishes its finish only after validating and cleaning up.
          // MEAI consumers add usage updates, so expose just the latest cumulative report.
          finish = update;
          Current = snapshot;
          snapshot = null;
          return true;
        }
        Current = update;
        return true;
      }
      // An interrupted or incomplete exchange must not publish a provisional snapshot.
      observation.Finish(streamEnded: true);
      return false;
    }

    public async ValueTask DisposeAsync() {
      try {
        await updates.DisposeAsync();
      } finally {
        // Caller cancellation cannot discard consumption already observed before failure or Stop.
        observation.Finish();
      }
    }
  }
}
