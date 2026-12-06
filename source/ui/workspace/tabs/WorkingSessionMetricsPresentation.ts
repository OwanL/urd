import type { SessionMetricsValue } from "../../sessions/SessionMetrics.ts";
import { formatSummaryCost } from "../../usage/UsagePresentation.ts";
import { formatWorkingTime, workingMilliseconds } from "../../chat/composer/SessionWorkingTime.ts";

export function workingSessionMetrics(value: SessionMetricsValue | null, now: number) {
  const snapshot = value?.metrics;
  const time = snapshot?.workingTime;
  const fenced = snapshot?.admissionFenced;
  const incompleteTime = time?.hasUnknownDuration || (time?.startedAt && fenced);
  const staleTime = time && value?.snapshotFailed;
  const duration = time
    ? formatWorkingTime(fenced ? time.completedMilliseconds : workingMilliseconds(time, now))
    : "—";
  const timeText = incompleteTime ? `≥${duration}` : staleTime ? `≈${duration}` : duration;
  const timeLabel = time
    ? `${incompleteTime ? "at least " : ""}${duration}${staleTime ? ", stale" : ""}`
    : value?.snapshotFailed
      ? "Unavailable"
      : "Not available yet";

  const usage = value?.usage;
  const cost = usage ? formatSummaryCost(usage) : "—";
  const partialCost = usage && (usage.totals.unknownRequests > 0 || !usage.totalsComplete);
  const estimatedCost = usage && usage.totals.estimatedRequests > 0;
  const activeCost = usage && usage.totals.activeRequests > 0;
  const staleCost = usage && value?.usageFailed;
  const uncertainCost = partialCost || estimatedCost || activeCost || staleCost;
  const costText = cost !== "—" && uncertainCost ? `≈${cost}` : cost;
  const costLabel =
    cost === "—" ? (usage || value?.usageFailed ? "Unavailable" : "Not available yet") : cost;

  return {
    time: { text: timeText, label: `Working time: ${timeLabel}` },
    cost: {
      text: costText,
      label: `Session API-equivalent cost: ${costLabel}${partialCost ? ", incomplete" : ""}${estimatedCost ? ", includes estimates" : ""}${activeCost ? ", active requests" : ""}${staleCost ? ", stale" : ""}`,
    },
  };
}
