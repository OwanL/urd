namespace Urd.Core.Providers;

// Shared across a conversation's sequential executions; it does not own a connection.
internal sealed class ResponsesSocketFallback {
  private (Guid ConnectionId, long Generation, long CredentialVersion)? pending;

  internal void Schedule(ProviderState state) => pending = (state.Connection.Id, state.Generation, state.CredentialVersion);

  internal bool TryConsume(ProviderState state) {
    if (pending != (state.Connection.Id, state.Generation, state.CredentialVersion))
      return false;
    pending = null;
    return true;
  }
}
