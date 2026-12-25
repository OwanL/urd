export interface AffectedSession {
  readonly id: string;
  readonly title: string | null;
  readonly agentCount: number;
  readonly retrying: boolean;
  readonly retryAttempt: number | null;
}

export interface ProviderHealth {
  readonly id: string;
  readonly name: string;
  readonly state: "healthy" | "down" | "recovering";
  readonly downSince: string | null;
  readonly downForMs: number;
  readonly nextProbeAt: string | null;
  readonly probeEligible: boolean;
  readonly reason: string | null;
  readonly httpStatus: number | null;
  readonly waitingCount: number;
  readonly queuedRetryAt: string | null;
  readonly outagePauseAt: string | null;
  readonly affectedSessions: readonly AffectedSession[];
  readonly slowStreams?: readonly {
    readonly id: string;
    readonly agentCount: number;
    readonly pauseAt: string;
  }[];
  readonly retries?: readonly {
    readonly id: string;
    readonly reason: string;
  }[];
}

const warningDelayMs = 30_000;
export const noProviderHealth: readonly ProviderHealth[] = [];

export function providerWarningVisible(health: readonly ProviderHealth[]): boolean {
  return health.some(
    (provider) => provider.state === "down" && provider.downForMs >= warningDelayMs,
  );
}

export function providerHealthHasActiveIncidents(health: readonly ProviderHealth[]): boolean {
  return health.some(
    ({ state, waitingCount, slowStreams, retries }) =>
      state === "down" ||
      waitingCount > 0 ||
      (slowStreams?.length ?? 0) > 0 ||
      (retries?.length ?? 0) > 0,
  );
}

export function providerHealthNeedsPolling(
  health: readonly ProviderHealth[],
  healthHintsAvailable: boolean,
): boolean {
  return (
    !healthHintsAvailable ||
    health.some(({ state, waitingCount }) => state === "down" || waitingCount > 0)
  );
}

export function providerFailureLabel(provider: ProviderHealth): string {
  if (provider.httpStatus === 529) return "overloaded";
  if (provider.reason === "rateLimited" || provider.httpStatus === 429) return "rate limited";
  if (provider.reason === "incompleteResponse") return "response interrupted";
  if (provider.reason === "invalidProviderResponse") return "invalid response";
  return "unavailable";
}

export function probeLabel(provider: ProviderHealth, now: number): string {
  if (provider.nextProbeAt) {
    const delay = secondsUntil(provider.nextProbeAt, now);
    return delay > 0 ? `Next retry in ${delay}s` : "Retry due";
  }
  return provider.probeEligible ? "Waiting to probe" : "Probe in progress";
}

export function affectedSessionLabel(session: AffectedSession): string {
  return `${session.title || `Chat ${session.id.slice(0, 8)}`} (${agentCountLabel(session.agentCount)})`;
}

export function agentCountLabel(count: number): string {
  return `${count} ${count === 1 ? "agent" : "agents"}`;
}

export function secondsUntil(timestamp: string, now: number): number {
  return Math.max(0, Math.ceil((Date.parse(timestamp) - now) / 1000));
}
