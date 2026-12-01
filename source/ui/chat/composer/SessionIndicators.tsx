import { HoverPopover } from "../../controls/HoverPopover.tsx";
import { UsageControl } from "../../usage/UsageControl.tsx";
import type { SessionContextUsage, SessionWorkingTime } from "../../sessions/SessionSnapshot.ts";
import { formatTokenCount } from "../TokenCountFormatting.ts";
import type { PromptCacheState } from "./usePromptCache.ts";
import { PromptCacheDetails } from "./PromptCacheDetails.tsx";
import { PromptCacheWarning } from "./PromptCacheWarning.tsx";
import { WorkingTimeControl } from "./WorkingTimeControl.tsx";
import "./session-context.css";

interface SessionIndicatorsProps {
  contextUsage: SessionContextUsage | null;
  contextWindow: number | null;
  workingTime: SessionWorkingTime | null;
  active: boolean;
  fenced: boolean;
  sessionId: string;
  usageActive: boolean;
  usageBusy: boolean;
  usageRefresh: number | string;
  promptCache: PromptCacheState;
  compaction?: {
    canCompact: boolean;
    status: "requesting" | "queued" | "running" | null;
    message: string | null;
    unavailableReason: string | null;
    onCheck: (() => void) | undefined;
    onCompact(): void;
    onCancel: (() => void) | undefined;
  };
}

export function SessionIndicators({
  contextUsage,
  contextWindow,
  workingTime,
  active,
  fenced,
  sessionId,
  usageActive,
  usageBusy,
  usageRefresh,
  promptCache,
  compaction,
}: SessionIndicatorsProps) {
  const warning =
    usageActive && !promptCache.failed && !promptCache.refreshing
      ? promptCache.summary?.warning
      : null;

  const source = contextUsage?.source;
  const contextLabel = `${source === "estimated" ? "~" : ""}${formatTokenCount(contextUsage?.usedTokens)}/${formatTokenCount(contextWindow)}`;
  const contextDetail =
    source === "estimated"
      ? "Estimated usage"
      : source === "lastMeasured"
        ? "Last measured usage"
        : null;
  const {
    status: compactionStatus = null,
    message: compactionMessage,
    unavailableReason: compactionUnavailableReason,
    canCompact = false,
    onCheck: onCheckCompaction,
    onCancel: onCancelCompaction,
  } = compaction ?? {};
  const cancelAvailable = compactionStatus === "queued" && onCancelCompaction !== undefined;
  const compactStatus =
    compactionStatus === "running"
      ? "Compacting…"
      : compactionStatus === "queued"
        ? "Queued"
        : compactionStatus === "requesting"
          ? "Requesting…"
          : null;
  const actionAvailable =
    compactionStatus === null && (canCompact || onCheckCompaction !== undefined);
  const compactionHelp =
    !compactStatus && !actionAvailable && compactionUnavailableReason !== compactionMessage
      ? compactionUnavailableReason
      : null;
  const contextAccessibleLabel = `Context window: ${contextLabel}${contextDetail ? `, ${contextDetail.toLowerCase()}` : ""}`;
  const ratio = contextUsage && contextWindow ? contextUsage.usedTokens / contextWindow : 0;

  return (
    <div class="session-indicators">
      <WorkingTimeControl
        time={workingTime}
        active={active}
        fenced={fenced}
        visible={usageActive}
      />
      <div class="session-indicator-item">
        <span class="session-indicator-name" aria-hidden="true">
          Session cost
        </span>
        <UsageControl
          label="Session"
          sessionId={sessionId}
          active={usageActive}
          busy={usageBusy}
          refreshKey={usageRefresh}
          class="session-usage-control"
        />
      </div>
      <div class="session-indicator-item">
        <span class="session-indicator-name" aria-hidden="true">
          Context
        </span>
        <div class="session-context-group">
          <HoverPopover
            label={`${contextAccessibleLabel}${compactStatus ? `, ${compactStatus}` : ""}`}
            surfaceLabel="Context details"
            class={`session-indicator session-context-indicator ${ratio >= 0.85 ? "is-critical" : ratio >= 0.7 ? "is-warning" : ""}`}
            surfaceClass="session-context-popover"
            enabled={Boolean(usageActive || compaction)}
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
                {(actionAvailable || cancelAvailable) && (
                  <button
                    type="button"
                    class="session-context-compaction"
                    onClick={() => {
                      if (cancelAvailable) onCancelCompaction();
                      else if (onCheckCompaction) onCheckCompaction();
                      else compaction?.onCompact();
                    }}
                  >
                    {cancelAvailable
                      ? "Cancel compaction"
                      : onCheckCompaction
                        ? "Check compaction"
                        : "Compact"}
                  </button>
                )}
              </div>
            }
          >
            {contextLabel}
            {compactStatus && (
              <span class="session-context-status" aria-hidden="true">
                {compactStatus}
              </span>
            )}
          </HoverPopover>
          {warning && <PromptCacheWarning key={sessionId} warning={warning} cache={promptCache} />}
        </div>
      </div>
    </div>
  );
}
