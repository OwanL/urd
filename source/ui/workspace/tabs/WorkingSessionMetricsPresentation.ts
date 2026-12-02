import type { SessionSnapshot } from "../../sessions/SessionSnapshot.ts";
import type { UsageSummary } from "../../usage/Usage.ts";
import { formatSummaryCost } from "../../usage/UsagePresentation.ts";
import { formatTokenCount } from "../../chat/TokenCountFormatting.ts";
import { formatWorkingTime, workingMilliseconds } from "../../chat/composer/SessionWorkingTime.ts";

export function workingSessionMetrics(
  snapshot: SessionSnapshot | null,
  usage: UsageSummary | null,
  now: number,
) {
  const time = snapshot?.workingTime;
  const incompleteTime = Boolean(
    time?.hasUnknownDuration || (time?.startedAt && snapshot?.admissionFenced),
  );
  const duration = time
    ? `${incompleteTime ? "≥" : ""}${formatWorkingTime(snapshot?.admissionFenced ? time.completedMilliseconds : workingMilliseconds(time, now))}`
    : "—";
  const cost = usage ? formatSummaryCost(usage) : "—";
  const partialCost = Boolean(
    usage && (usage.totals.unknownRequests > 0 || usage.totalsComplete === false),
  );
  const estimatedCost = Boolean(usage && usage.totals.estimatedRequests > 0);
  const activeCost = Boolean(usage && usage.totals.activeRequests > 0);
  const context = snapshot?.contextUsage;
  const contextValue = `${context?.source === "estimated" ? "~" : ""}${formatTokenCount(context?.usedTokens)}/${formatTokenCount(snapshot?.latestLlmSelection?.contextWindow)}`;
  return {
    duration,
    incompleteTime,
    cost,
    partialCost,
    estimatedCost,
    activeCost,
    context,
    contextValue,
  };
}
