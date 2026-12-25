namespace Urd.Core.Providers;

// Live inference admission state for a saved provider connection, never persisted.
public sealed record ProviderHealthSnapshot(ProviderHealthState State, DateTimeOffset? DownSince,
    DateTimeOffset? LastUsefulProgressAt, DateTimeOffset? NextProbeAt, ProviderFailure? Reason, int? HttpStatus,
    int WaitingCount, IReadOnlyDictionary<Guid, int> WaitingByAgent, bool ProbeEligible = false) {
  internal TimeSpan ContinuousDownTime { get; init; }
  internal DateTimeOffset? QueuedRetryAt { get; init; }
  internal DateTimeOffset? OutagePauseAt { get; init; }
  internal IReadOnlyList<ProviderHealthWait> Waiters { get; init; } = [];
  internal IReadOnlyList<ProviderHealthSlowStream> SlowStreams { get; init; } = [];
  internal IReadOnlyList<ProviderHealthRetry> Retries { get; init; } = [];

  internal static ProviderHealthSnapshot Empty { get; } = new(ProviderHealthState.Healthy, null, null, null, null,
      null, 0, System.Collections.Immutable.ImmutableDictionary<Guid, int>.Empty);
}

// A queued request's attributed agent and, for actual retries, the next attempt number.
internal readonly record struct ProviderHealthWait(Guid AgentId, int? RetryAttempt);

// A slow inference stream is owned by an admitted attempt, not its agent.
internal readonly record struct ProviderHealthSlowStream(Guid AgentId, DateTimeOffset PauseAt);

// A running HTTPS retry, distinct from a request queued for admission.
internal readonly record struct ProviderHealthRetry(Guid AgentId, string Reason);

// Recovering still limits admissions; only Down requires a probe.
public enum ProviderHealthState { Healthy, Down, Recovering }
