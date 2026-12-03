import type { SessionContextUsage, SessionWorkingTime } from "./SessionSnapshot.ts";
import type { UsageTotals } from "../usage/Usage.ts";

export interface SessionMetricsValue {
  metrics: {
    admissionFenced: boolean;
    workingTime: Omit<SessionWorkingTime, "breakdown">;
    contextUsage: SessionContextUsage | null;
    contextWindow: number | null;
  } | null;
  usage: { totals: UsageTotals; totalsComplete: boolean } | null;
  snapshotFailed: boolean;
  usageFailed: boolean;
}

export function isSessionMetricsValue(
  event: Record<string, unknown>,
): event is Record<string, unknown> & SessionMetricsValue {
  if (typeof event.snapshotFailed !== "boolean" || typeof event.usageFailed !== "boolean")
    return false;
  if (event.metrics !== null) {
    if (typeof event.metrics !== "object" || event.metrics === null) return false;
    const metrics = event.metrics as Record<string, unknown>;
    if (
      typeof metrics.admissionFenced !== "boolean" ||
      (metrics.contextWindow !== null && typeof metrics.contextWindow !== "number") ||
      typeof metrics.workingTime !== "object" ||
      metrics.workingTime === null
    )
      return false;
    const time = metrics.workingTime as Record<string, unknown>;
    if (
      typeof time.completedMilliseconds !== "number" ||
      (time.startedAt !== null && typeof time.startedAt !== "string") ||
      typeof time.hasUnknownDuration !== "boolean"
    )
      return false;
    if (metrics.contextUsage !== null) {
      if (typeof metrics.contextUsage !== "object" || metrics.contextUsage === null) return false;
      const context = metrics.contextUsage as Record<string, unknown>;
      if (
        typeof context.usedTokens !== "number" ||
        !["measured", "estimated", "lastMeasured"].includes(context.source as string)
      )
        return false;
    }
  }
  if (event.usage !== null) {
    if (typeof event.usage !== "object" || event.usage === null) return false;
    const usage = event.usage as Record<string, unknown>;
    if (
      typeof usage.totalsComplete !== "boolean" ||
      typeof usage.totals !== "object" ||
      usage.totals === null
    )
      return false;
    const totals = usage.totals as Record<string, unknown>;
    if (
      !["costUsd", "requests", "estimatedRequests", "unknownRequests", "activeRequests"].every(
        (key) => typeof totals[key] === "number" && Number.isFinite(totals[key]),
      )
    )
      return false;
  }
  return true;
}
