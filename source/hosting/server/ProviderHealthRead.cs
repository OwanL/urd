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
      SlowStream[] slowStreams = ProjectSlowStreams(health.SlowStreams, agentId => FindOwner(agentId)?.Id);
      return new ProviderStatus(connection.Id, connection.Name, health.State, health.DownSince,
          (long)health.ContinuousDownTime.TotalMilliseconds, health.NextProbeAt, health.ProbeEligible,
          health.Reason, health.HttpStatus, health.WaitingCount, health.QueuedRetryAt, health.OutagePauseAt,
          affected, slowStreams, ProjectRetries(health.Retries, agentId => FindOwner(agentId)?.Id));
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

  internal static Retry[] ProjectRetries(IReadOnlyList<ProviderHealthRetry> retries, Func<Guid, Guid?> findOwner) {
    if (retries.Count == 0) return [];
    return retries.Select(retry => (Owner: findOwner(retry.AgentId), retry.Reason))
        .Where(item => item.Owner is not null).Select(item => new Retry(item.Owner!.Value, item.Reason))
        .Distinct().ToArray();
  }

  internal static SlowStream[] ProjectSlowStreams(IReadOnlyList<ProviderHealthSlowStream> streams,
      Func<Guid, Guid?> findOwner) {
    if (streams.Count == 0) return [];
    return streams.Select(stream => (Stream: stream, Owner: findOwner(stream.AgentId)))
        .Where(item => item.Owner is not null).GroupBy(item => item.Owner!.Value)
        .Select(group => new SlowStream(group.Key,
            group.Select(item => item.Stream.AgentId).Distinct().Count(),
            group.Min(item => item.Stream.PauseAt)))
        .OrderBy(stream => stream.Id).ToArray();
  }

  private sealed record ProviderStatus(Guid Id, string Name, ProviderHealthState State, DateTimeOffset? DownSince,
      long DownForMs, DateTimeOffset? NextProbeAt, bool ProbeEligible, ProviderFailure? Reason, int? HttpStatus,
      int WaitingCount, DateTimeOffset? QueuedRetryAt, DateTimeOffset? OutagePauseAt,
      AffectedSession[] AffectedSessions, SlowStream[] SlowStreams, Retry[] Retries);

  private sealed record AffectedSession(Guid Id, string? Title, int AgentCount, bool Retrying, int? RetryAttempt);
  internal sealed record SlowStream(Guid Id, int AgentCount, DateTimeOffset PauseAt);
  internal sealed record Retry(Guid Id, string Reason);
}
