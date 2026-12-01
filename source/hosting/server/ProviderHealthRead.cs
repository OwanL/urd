using Urd.Core.Providers;
using Urd.Core.Storage;

namespace Urd.Server;

// Display-only inference observations grouped under the chats that own the waiting agents.
internal static class ProviderHealthRead {
  internal static async Task<IResult> ReadAsync(ProviderManager providers, SessionStorage sessions, CancellationToken cancellation) {
    IReadOnlyList<ProviderConnection> connections = await providers.ListAsync(cancellation);
    var owners = new Dictionary<Guid, (Guid Id, string? Title)?>();
    return Results.Ok(connections.Select(connection => {
      cancellation.ThrowIfCancellationRequested();
      ProviderHealthSnapshot health = providers.ReadHealth(connection.Id);
      AffectedSession[] affected = health.Waiters.Select(waiter => (Waiter: waiter, Owner: FindOwner(waiter.AgentId)))
          .Where(item => item.Owner is not null).GroupBy(item => item.Owner!.Value.Id)
          .Select(group => new AffectedSession(group.Key, group.First().Owner!.Value.Title,
              group.Select(item => item.Waiter.AgentId).Distinct().Count(),
              group.Any(item => item.Waiter.RetryAttempt is not null),
              group.Count() == 1 ? group.Single().Waiter.RetryAttempt : null)).ToArray();
      return new ProviderStatus(connection.Id, connection.Name, health.State, health.DownSince,
          (long)health.ContinuousDownTime.TotalMilliseconds, health.NextProbeAt, health.ProbeEligible,
          health.Reason, health.HttpStatus, health.WaitingCount, health.QueuedRetryAt, health.OutagePauseAt, affected);
    }).ToArray());

    (Guid Id, string? Title)? FindOwner(Guid agentId) {
      cancellation.ThrowIfCancellationRequested();
      if (!owners.TryGetValue(agentId, out var owner)) {
        owner = sessions.ReadOwningChat(agentId);
        owners.Add(agentId, owner);
      }
      return owner;
    }
  }

  private sealed record ProviderStatus(Guid Id, string Name, ProviderHealthState State, DateTimeOffset? DownSince,
      long DownForMs, DateTimeOffset? NextProbeAt, bool ProbeEligible, ProviderFailure? Reason, int? HttpStatus,
      int WaitingCount, DateTimeOffset? QueuedRetryAt, DateTimeOffset? OutagePauseAt, AffectedSession[] AffectedSessions);

  private sealed record AffectedSession(Guid Id, string? Title, int AgentCount, bool Retrying, int? RetryAttempt);
}
