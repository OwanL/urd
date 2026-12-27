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

export function SessionIndicators({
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
    <div class="session-indicators">
      <WorkingTimeControl
        time={workingTime}
        active={active}
        fenced={fenced}
        visible={usageActive}
        agentTimeClient={agentTimeClient}
        sessionId={sessionId}
        busy={usageBusy}
      />
      <div class="session-indicator-item" data-accounting-item="cost">
        <span class="session-indicator-name" aria-hidden="true">
          Session cost
        </span>
        <UsageControl
          label="Session"
          sessionId={sessionId}
          active={usageActive}
          busy={usageBusy}
          refreshKey={usageRefresh}
          pushed={pushedUsage}
          class="session-usage-control"
        />
      </div>
      <div class="session-indicator-item" data-accounting-item="context">
        <span class="session-indicator-name" aria-hidden="true">
          Context
        </span>
        <div class="session-context-group">
          <Tooltip
            dismissOnClick={false}
            disabled={!usageActive && !compactStatus && !compactionMessage && !compactionHelp}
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
          {warning && <PromptCacheWarning key={sessionId} warning={warning} cache={promptCache} />}
        </div>
      </div>
    </div>
  );
}
