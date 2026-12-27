import { useMemo } from "preact/hooks";
import type { UsageRange } from "./Usage.ts";
import type { SessionMetricsValue } from "../sessions/SessionMetrics.ts";
import { UsageClient } from "./UsageClient.ts";
import { UsageDetails } from "./UsageDetails.tsx";
import { HoverPopover } from "../controls/HoverPopover.tsx";
import { formatSummaryCost } from "./UsagePresentation.ts";
import { useUsageSummary } from "./useUsageSummary.ts";
import "./usage.css";

export function UsageControl({
  label,
  sessionId,
  range,
  active,
  busy = false,
  refreshKey,
  pushed,
  class: className,
}: {
  label: string;
  sessionId?: string;
  range?: UsageRange;
  active: boolean;
  busy?: boolean;
  refreshKey: number | string;
  pushed?: SessionMetricsValue | null | undefined;
  class?: string;
}) {
  const client = useMemo(() => new UsageClient(new URL(window.location.href)), []);
  const state = useUsageSummary({
    client,
    enabled: active && pushed === undefined,
    pollMilliseconds: busy ? 1_000 : 15_000,
    refreshKey,
    ...(sessionId ? { sessionId } : { range: range ?? "day" }),
    detail: false,
  });
  const summary = pushed === undefined ? state.summary : pushed?.usage;
  const stale = pushed === undefined ? state.stale : pushed?.usageFailed;
  const value = summary ? formatSummaryCost(summary) : stale ? "Unavailable" : "…";
  const staleLabel = stale ? (summary ? ", stale" : ", unavailable") : "";
  const scope = sessionId ? "Session" : label;
  return (
    <HoverPopover
      label={`${scope} API-equivalent cost: ${value}${staleLabel}`}
      surfaceLabel={`Usage details: ${sessionId ? "this session" : label}`}
      class={`usage-control${className ? ` ${className}` : ""}`}
      surfaceClass="usage-popover detail-card"
      growFromAnchor
      enabled={active}
      content={
        <UsageDetails
          key={sessionId ?? range ?? "day"}
          client={client}
          knownCost={summary ? `${value}${stale ? " · stale" : ""}` : null}
          {...(sessionId ? { sessionId } : { range: range ?? "day" })}
        />
      }
    >
      <span class="usage-control-value">{value}</span>
      {stale && (
        <span class="usage-stale-mark" aria-hidden="true">
          · stale
        </span>
      )}
    </HoverPopover>
  );
}
