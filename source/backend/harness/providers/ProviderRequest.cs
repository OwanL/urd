namespace Urd.Core.Providers;

// Tracks one owned provider request through cancellation and cleanup, without durable execution state.
internal sealed class ProviderRequest(Guid connectionId, TimeSpan? timeout, CancellationToken cancellationToken) {
  internal Guid ConnectionId { get; } = connectionId;
  internal ProviderCancellation Cancellation { get; } = new(timeout ?? TimeSpan.FromMinutes(2), cancellationToken);
  internal TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

}
