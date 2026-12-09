using Urd.Core.Context;

namespace Urd.Core.Sessions;

public sealed partial class SessionManager {
  // Discover children from this manager's registry without opening or subscribing to any session.
  public Task<IReadOnlyList<SubagentDiscovery>> ListLiveSubagentsAsync(Guid primaryId,
      CancellationToken cancellation = default) => registry.RunOpenAsync(() => {
        if (store.Sessions.Read(primaryId) is not { Kind: SessionKind.Primary })
          throw new KeyNotFoundException($"Primary session '{primaryId}' does not exist.");

        return store.Sessions.ReadSubagentDiscoveries(registry.LiveDescendantIds(primaryId),
            id => registry.FindChild(id)!.Bucket);
      }, cancellation);

  public async Task<SubagentCall?> FindSubagentByCallAsync(Guid parentId, Guid requestId, string callId,
      CancellationToken cancellation = default) {
    SubagentSession? child = null;
    StoredSubagentCall? stored = await registry.RunOpenAsync(() => store.Sessions.ReadSubagentCall(parentId, requestId,
        callId, id => (child = registry.FindChild(id))?.Bucket), cancellation);
    // Never take the child guard while holding the registry lock or a read transaction.
    return child is not null && stored is { ActiveExecutionId: not null }
        ? await child.WithLiveCallStateAsync(stored, cancellation) : stored?.Call;
  }
}
