namespace Urd.Core.Providers;

// Shared across a conversation's sequential executions; it does not own a connection.
internal sealed class ChatGptSocketFallback {
  private (Guid ConnectionId, long Generation)? pending;

  internal void Schedule(ProviderState state) => pending = (state.Connection.Id, state.Generation);

  internal bool TryConsume(ProviderState state) {
    if (pending != (state.Connection.Id, state.Generation))
      return false;
    pending = null;
    return true;
  }
}
