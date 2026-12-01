import {
  agentCountLabel,
  providerFailureLabel,
  secondsUntil,
  type ProviderHealth,
} from "../providers/ProviderHealth.ts";
import type { SessionPause } from "../sessions/SessionSnapshot.ts";
import { formatClockTime } from "./prepass/PrepassFormatting.ts";

export function pauseLabel(notice: SessionPause): string {
  const provider = notice.providerName || "Provider";
  const cause = {
    outage: `${provider} unavailable for 10 minutes`,
    quota: `${provider} quota or billing limit reached`,
    interrupted: "Run interrupted",
  }[notice.reason];
  return `Paused: ${cause}. ${agentCountLabel(notice.agentCount)} paused.`;
}

export function providerWaitRows(
  health: readonly ProviderHealth[],
  sessionId: string,
  now: number,
) {
  return health.flatMap((provider) => {
    const session = provider.affectedSessions.find(({ id }) => id === sessionId);
    if (!session) return [];
    const reason = provider.state === "recovering" ? "recovering" : providerFailureLabel(provider);
    const lead = `Waiting on ${provider.name}: ${reason}.`;
    const waiting = session.retrying ? "Retrying" : "Queued";
    const attempt = session.retryAttempt ? `attempt ${session.retryAttempt}` : null;
    const queued = provider.queuedRetryAt;
    const remaining = queued ? secondsUntil(queued, now) : 0;
    const when = queued
      ? remaining > 0
        ? `next in ${remaining}s`
        : "retry due"
      : provider.state !== "down"
        ? null
        : provider.probeEligible
          ? "waiting to probe"
          : "probe in progress";
    const describe = (timing: string | null) => {
      const details = [attempt, timing].filter(Boolean).join(", ");
      return details ? `${waiting} (${details}).` : `${waiting}.`;
    };
    const pauseTime = formatClockTime(provider.outagePauseAt);
    const pause = pauseTime ? `Will pause at ${pauseTime} if it doesn’t recover.` : null;
    return [
      {
        id: provider.id,
        lead,
        timing: describe(when),
        announcement: describe(queued ? `next retry at ${formatClockTime(queued)}` : when),
        pause,
      },
    ];
  });
}
