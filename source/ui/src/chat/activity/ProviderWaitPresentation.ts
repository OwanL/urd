import {
  agentCountLabel,
  providerFailureLabel,
  secondsUntil,
  type ProviderHealth,
} from "../../providers/ProviderHealth.ts";
import type { SessionPause } from "../../sessions/SessionSnapshot.ts";
import { formatClockTime } from "../../ClockTime.ts";

export function pauseLabel(notice: SessionPause): string {
  const provider = notice.providerName || "Provider";
  const paused = `${agentCountLabel(notice.agentCount)} paused`;
  if (notice.reason === "outage" && notice.streamTimeout) {
    const cause =
      notice.streamTimeout === "model"
        ? `no model progress from ${provider} for 10 minutes`
        : `no data from ${provider} for 45 seconds after one automatic retry`;
    return `${paused}: ${cause}.`;
  }
  if (notice.reason === "outage")
    return `${paused}: no complete reply from ${provider}. Retrying may incur another charge.`;
  const cause = {
    quota: `${provider} quota or billing limit reached`,
    interrupted: "Run interrupted",
  }[notice.reason];
  return `Paused: ${cause}. ${paused}.`;
}

export function providerWaitRows(
  health: readonly ProviderHealth[],
  sessionId: string,
  now: number,
  includeSlowStreams = true,
) {
  return health.flatMap((provider) => {
    const session = provider.affectedSessions.find(({ id }) => id === sessionId);
    const slowStream = includeSlowStreams
      ? provider.slowStreams?.find(({ id }) => id === sessionId)
      : undefined;
    const retries = provider.retries?.filter(({ id }) => id === sessionId) ?? [];
    const rows = [];
    if (session) {
      const reason =
        provider.state === "recovering" ? "recovering" : providerFailureLabel(provider);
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
      rows.push({
        id: provider.id,
        lead,
        timing: describe(when),
        announcement: describe(queued ? `next retry at ${formatClockTime(queued)}` : when),
        pause,
      });
    }
    for (const [index, retry] of retries.entries()) {
      const retrying = "Retrying over HTTPS.";
      rows.push({
        id: `${provider.id}/retry/${retry.id}/${index}`,
        lead: `${provider.name}: ${retry.reason}.`,
        timing: retrying,
        announcement: retrying,
        pause: null,
      });
    }
    if (slowStream) {
      const progress = `No model progress for at least 2 minutes (${agentCountLabel(slowStream.agentCount)}).`;
      const pauseDeadline = Date.parse(slowStream.pauseAt);
      const pauseTime = pauseDeadline > now ? formatClockTime(slowStream.pauseAt) : null;
      rows.push({
        id: `${provider.id}/slow-stream`,
        lead: `Waiting on ${provider.name}.`,
        timing: progress,
        announcement: progress,
        pause: pauseTime ? `Timeout at ${pauseTime} if this continues.` : null,
      });
    }
    return rows;
  });
}
