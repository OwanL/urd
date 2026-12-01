namespace Urd.Core.Providers;

// Tracks one owned provider request through cancellation and cleanup, without durable execution state.
internal sealed class ProviderRequest(Guid connectionId, TimeSpan? timeout, ProviderHealth? health,
    CancellationToken cancellationToken) {
  internal Guid ConnectionId { get; } = connectionId;
  internal ProviderHealth? Health { get; } = health;
  internal ProviderCancellation Cancellation { get; } = new(timeout ?? TimeSpan.FromMinutes(2), cancellationToken);
  internal TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

}
