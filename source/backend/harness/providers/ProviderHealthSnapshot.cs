namespace Urd.Core.Providers;

// Live inference admission state for a saved provider connection, never persisted.
public sealed record ProviderHealthSnapshot(ProviderHealthState State, DateTimeOffset? DownSince,
    DateTimeOffset? LastUsefulProgressAt, DateTimeOffset? NextProbeAt, ProviderFailure? Reason, int? HttpStatus,
    int WaitingCount, IReadOnlyDictionary<Guid, int> WaitingByAgent, bool ProbeEligible = false) {
  internal static ProviderHealthSnapshot Empty { get; } = new(ProviderHealthState.Healthy, null, null, null, null,
      null, 0, System.Collections.Immutable.ImmutableDictionary<Guid, int>.Empty);
}

// Recovering still limits admissions; only Down requires a probe.
public enum ProviderHealthState { Healthy, Down, Recovering }
