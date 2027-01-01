import { useLayoutEffect, useRef, useState } from "preact/hooks";
import { Tooltip } from "../../controls/Tooltip.tsx";
import { UsageControl } from "../../usage/UsageControl.tsx";
import type { SessionContextUsage, SessionWorkingTime } from "../../sessions/SessionSnapshot.ts";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import type { SessionMetricsValue } from "../../sessions/SessionMetrics.ts";
import { contextMeter } from "../TokenCountFormatting.ts";
import type { PromptCacheState } from "./prompt-cache/usePromptCache.ts";
import { PromptCacheDetails } from "./prompt-cache/PromptCacheDetails.tsx";
import { PromptCacheWarning } from "./prompt-cache/PromptCacheWarning.tsx";
import { WorkingTimeControl } from "./working-time/WorkingTimeControl.tsx";
import "./session-context.css";

interface SessionIndicatorsProps {
  focusFallback?: () => void;
  contextUsage: SessionContextUsage | null;
  contextWindow: number | null;
  workingTime: SessionWorkingTime | null;
  agentTimeClient?: SessionClient;
  active: boolean;
  fenced: boolean;
  sessionId: string;
  usageActive: boolean;
  usageBusy: boolean;
  usageRefresh: number | string;
  pushedUsage?: SessionMetricsValue | null | undefined;
  promptCache: PromptCacheState;
  compaction?: {
    offerCompact: boolean;
    reserveCompactWidth?: boolean;
    offerCancel: boolean;
    status: "requesting" | "queued" | "running" | null;
    message: string | null;
    unavailableReason: string | null;
    onCheck: (() => void) | undefined;
    onCompact: (() => void) | undefined;
    onCancel: (() => void) | undefined;
  };
}

function useIndicatorLayout(focusFallback?: () => void) {
  const row = useRef<HTMLDivElement>(null);
  const cost = useRef<HTMLDivElement>(null);
  const context = useRef<HTMLDivElement>(null);
  const time = useRef<HTMLDivElement>(null);
  const [visible, setVisible] = useState({ cost: true, context: true, time: true });

  useLayoutEffect(() => {
    const group = row.current!;
    const observer = new ResizeObserver(() => {
      if (!group.getClientRects().length) return;
      let remaining = group.getBoundingClientRect().width;
      let lostFocus = false;
      function fits(item: HTMLDivElement) {
        const width = item.getBoundingClientRect().width;
        if (width > remaining) {
          lostFocus ||= item.contains(document.activeElement);
          return false;
        }
        remaining -= width;
        return true;
      }

      // Allocate space in priority order without changing the desktop reading order.
      const next = {
        cost: fits(cost.current!),
        context: fits(context.current!),
        time: fits(time.current!),
      };
      if (lostFocus) focusFallback?.();
      setVisible((previous) =>
        previous.cost === next.cost &&
        previous.context === next.context &&
        previous.time === next.time
          ? previous
          : next,
      );
    });
    for (const item of [group, cost.current!, context.current!, time.current!])
      observer.observe(item);
    return () => observer.disconnect();
  }, [focusFallback]);

  return { row, cost, context, time, visible };
}

export function SessionIndicators({
  focusFallback,
  contextUsage,
  contextWindow,
  workingTime,
  agentTimeClient,
  active,
  fenced,
  sessionId,
  usageActive,
  usageBusy,
  usageRefresh,
  pushedUsage,
  promptCache,
  compaction,
}: SessionIndicatorsProps) {
  const layout = useIndicatorLayout(focusFallback);
  const warning =
    usageActive && !promptCache.failed && !promptCache.refreshing
      ? promptCache.summary?.warning
      : null;

  const context = contextMeter(contextUsage, contextWindow);
  const {
    status: compactionStatus = null,
    message: compactionMessage,
    unavailableReason: compactionUnavailableReason,
    offerCompact = false,
    offerCancel = false,
    onCheck: onCheckCompaction,
    onCompact,
    onCancel: onCancelCompaction,
  } = compaction ?? {};
  const compactStatus =
    compactionStatus === "running"
      ? "Compacting…"
      : compactionStatus === "queued"
        ? "Queued"
        : compactionStatus === "requesting"
          ? "Requesting…"
          : null;
  const onCompactionAction =
    compactionStatus === "queued"
      ? onCancelCompaction
      : compactionStatus === null
        ? (onCheckCompaction ?? onCompact)
        : undefined;
  const showCompactionAction =
    compactionStatus === "queued"
      ? offerCancel
      : compactionStatus === null && (Boolean(onCheckCompaction) || offerCompact);
  const actionLabel =
    compactionStatus === "queued" ? "Cancel" : onCheckCompaction ? "Check" : "Compact";
  const compactionHelp =
    !compactStatus && !showCompactionAction && compactionUnavailableReason !== compactionMessage
      ? compactionUnavailableReason
      : null;
  const accessibleLabel = [
    context.label,
    compactStatus,
    showCompactionAction && (actionLabel === "Compact" ? actionLabel : `${actionLabel} compaction`),
  ]
    .filter(Boolean)
    .join(", ");

  return (
    <div class="session-indicators" ref={layout.row}>
      <div ref={layout.time} inert={!layout.visible.time}>
        <WorkingTimeControl
          time={workingTime}
          active={active}
          fenced={fenced}
          visible={usageActive && layout.visible.time}
          agentTimeClient={agentTimeClient}
          sessionId={sessionId}
          busy={usageBusy}
        />
      </div>
      <div ref={layout.cost} inert={!layout.visible.cost}>
        <UsageControl
          label="Session"
          sessionId={sessionId}
          active={usageActive && layout.visible.cost}
          busy={usageBusy}
          refreshKey={usageRefresh}
          pushed={pushedUsage}
          class="session-usage-control"
        />
      </div>
      <div ref={layout.context} inert={!layout.visible.context}>
        <Tooltip
          dismissOnClick={false}
          disabled={
            !layout.visible.context ||
            (!usageActive && !compactStatus && !compactionMessage && !compactionHelp)
          }
          content={
            <div class="session-context-details">
              {usageActive && <PromptCacheDetails {...promptCache} />}
              {compactStatus && (
                <span class="tooltip-detail" role="status">
                  {compactStatus}
                </span>
              )}
              {compactionMessage && <span class="tooltip-detail">{compactionMessage}</span>}
              {compactionHelp && <span class="tooltip-detail">{compactionHelp}</span>}
            </div>
          }
        >
          <button
            type="button"
            class={`session-indicator session-context-indicator ${showCompactionAction ? "has-compaction-action" : ""}`}
            data-context-level={context.level}
            aria-label={accessibleLabel}
            aria-disabled={compaction ? !onCompactionAction : undefined}
            onClick={onCompactionAction}
          >
            <span class="session-context-value" aria-hidden="true">
              {context.value}
              {compactStatus && <span class="session-context-status">{compactStatus}</span>}
            </span>
            {(showCompactionAction || compaction?.reserveCompactWidth) && (
              <span class="session-context-action" aria-hidden="true">
                {actionLabel}
              </span>
            )}
          </button>
        </Tooltip>
        {warning && (
          <PromptCacheWarning
            key={`${sessionId}:${layout.visible.context}`}
            warning={warning}
            cache={promptCache}
          />
        )}
      </div>
    </div>
  );
}
