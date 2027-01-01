import { useId, useLayoutEffect, useRef, useState } from "preact/hooks";
import { Popover } from "../../controls/Popover.tsx";
import { Tooltip } from "../../controls/Tooltip.tsx";
import { usesTouchInput } from "../../controls/input/TouchInput.ts";
import type { contextMeter } from "../TokenCountFormatting.ts";
import { PromptCacheDetails } from "./prompt-cache/PromptCacheDetails.tsx";
import type { PromptCacheState } from "./prompt-cache/usePromptCache.ts";
import "./session-context.css";

export interface ContextCompaction {
  offerCompact: boolean;
  reserveCompactWidth?: boolean;
  offerCancel: boolean;
  status: "requesting" | "queued" | "running" | null;
  message: string | null;
  unavailableReason: string | null;
  onCheck: (() => void) | undefined;
  onCompact: (() => void) | undefined;
  onCancel: (() => void) | undefined;
}

export function SessionContextControl({
  context,
  visible,
  promptCache,
  compaction,
}: {
  context: ReturnType<typeof contextMeter>;
  visible: boolean;
  promptCache: PromptCacheState;
  compaction: ContextCompaction | undefined;
}) {
  const anchor = useRef<HTMLButtonElement>(null);
  const id = useId();
  const [open, setOpen] = useState(false);
  const [query] = useState(() => window.matchMedia("(hover: none)"));
  const [touch, setTouch] = useState(query.matches);
  useLayoutEffect(() => {
    const update = () => setTouch(query.matches);
    query.addEventListener("change", update);
    return () => query.removeEventListener("change", update);
  }, [query]);
  useLayoutEffect(() => {
    if (!visible) setOpen(false);
  }, [visible]);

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
    !touch &&
      showCompactionAction &&
      (actionLabel === "Compact" ? actionLabel : `${actionLabel} compaction`),
  ]
    .filter(Boolean)
    .join(", ");

  const details = (
    <div class="session-context-details">
      <PromptCacheDetails {...promptCache} />
      {compactStatus && (
        <span class="tooltip-detail" role="status">
          {compactStatus}
        </span>
      )}
      {compactionMessage && <span class="tooltip-detail">{compactionMessage}</span>}
      {compactionHelp && <span class="tooltip-detail">{compactionHelp}</span>}
    </div>
  );

  return (
    <>
      <Tooltip content={details} dismissOnClick={false} disabled={!visible || touch || open}>
        <button
          ref={anchor}
          type="button"
          class={`session-indicator session-context-indicator ${showCompactionAction ? "has-compaction-action" : ""}`}
          data-context-level={context.level}
          aria-label={accessibleLabel}
          aria-disabled={!touch && compaction ? !onCompactionAction : undefined}
          aria-haspopup={touch || open ? "dialog" : undefined}
          aria-expanded={touch || open ? open : undefined}
          aria-controls={open ? id : undefined}
          onClick={(event) => {
            // A tap must never compact directly, including on a touchscreen with a mouse.
            if (touch || usesTouchInput(event) || open) setOpen(!open);
            else onCompactionAction?.();
          }}
        >
          <span class="session-context-value" aria-hidden="true">
            {context.value}
            {compactStatus && <span class="session-context-status">{compactStatus}</span>}
          </span>
          {!touch && (showCompactionAction || compaction?.reserveCompactWidth) && (
            <span class="session-context-action" aria-hidden="true">
              {actionLabel}
            </span>
          )}
        </button>
      </Tooltip>
      {open && visible && (
        <Popover
          id={id}
          anchor={anchor}
          label="Context window"
          class="session-context-popover detail-card detail-card-text"
          placement="above"
          onClose={() => setOpen(false)}
        >
          {details}
          {showCompactionAction && (
            <button
              key={actionLabel}
              type="button"
              class="session-compaction-action"
              disabled={!onCompactionAction}
              onClick={() => {
                setOpen(false);
                anchor.current?.focus({ preventScroll: true });
                onCompactionAction?.();
              }}
            >
              {actionLabel}
            </button>
          )}
        </Popover>
      )}
    </>
  );
}
