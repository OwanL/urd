import { useMemo, useLayoutEffect, useRef, useState } from "preact/hooks";
import { useLatestRead } from "../useLatestRead.ts";
import { prefersReducedMotion } from "../../preferences/MotionPreference.ts";
import { liveHeightTiming } from "../transcript/viewport/LiveTranscriptHeight.ts";
import { IconButton } from "../../controls/IconButton.tsx";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import type { PendingInputRemovalState } from "../ChatCommands.ts";

function previewSize(node: HTMLElement) {
  return {
    height: `${node.getBoundingClientRect().height}px`,
    marginBlock: getComputedStyle(node).marginBlock,
  };
}

export function PendingInputBubble({
  client,
  sessionId,
  submissionId,
  preview,
  completePreview = false,
  removalStatus,
  removeLabel,
  checkLabel,
  disabled = false,
  onRemove,
  onCheck,
}: {
  client?: SessionClient;
  sessionId?: string;
  submissionId?: string;
  preview: string | null;
  completePreview?: boolean;
  removalStatus: PendingInputRemovalState["status"] | undefined;
  removeLabel?: string | undefined;
  checkLabel?: string | undefined;
  disabled?: boolean;
  onRemove?: (() => void) | undefined;
  onCheck?: (() => void) | undefined;
}) {
  const previewElement = useRef<HTMLDivElement>(null);
  const resizingFrom = useRef<ReturnType<typeof previewSize> | null>(null);
  const [expanded, setExpanded] = useState(false);
  const [canExpand, setCanExpand] = useState(false);
  // A supplementary scalar may leave the 256-unit preview at 255 units.
  const mayBeTruncated = !completePreview && preview !== null && preview.length >= 255;

  const read = useMemo(
    () =>
      client && sessionId && submissionId
        ? (signal: AbortSignal) => client.getPendingInputText(sessionId, submissionId, signal)
        : null,
    [client, sessionId, submissionId],
  );
  const { value: fullText, failed, retry } = useLatestRead(read, expanded && mayBeTruncated);

  useLayoutEffect(() => {
    const node = previewElement.current;
    const from = resizingFrom.current;
    resizingFrom.current = null;
    if (!node || preview === null) return;

    // Measure overflow at rest. A short preview can temporarily fit as it
    // closes, which would remove the focused toggle in mid-animation.
    const updateOverflow = () => setCanExpand(node.scrollHeight > node.clientHeight + 1);
    const observer = expanded ? null : new ResizeObserver(updateOverflow);
    if (!expanded) updateOverflow();

    // Resize only this preview, not the live status row around all queued inputs.
    const motion =
      from && node.animate([from, previewSize(node)], { ...liveHeightTiming, fill: "both" });
    if (motion) {
      node.setAttribute("data-resizing", "");
      motion.onfinish = () => {
        node.removeAttribute("data-resizing");
        motion.cancel();
        observer?.observe(node);
      };
    } else observer?.observe(node);
    return () => {
      if (motion) {
        motion.onfinish = null;
        motion.cancel();
        node.removeAttribute("data-resizing");
      }
      observer?.disconnect();
    };
  }, [expanded, preview]);

  const status =
    removalStatus === "removing"
      ? "Removing…"
      : removalStatus === "checking"
        ? "Checking removal…"
        : removalStatus === "uncertain"
          ? "Removal status unknown."
          : null;

  return (
    <div class="chat-pending-input">
      <div
        ref={previewElement}
        tabIndex={expanded ? 0 : undefined}
        role={preview === null ? "status" : undefined}
        class={`chat-pending-input-preview message-text${expanded ? " is-expanded" : ""}`}
      >
        {(expanded ? fullText : null) ?? preview ?? status}
      </div>
      <div class="chat-pending-input-actions">
        {(canExpand || mayBeTruncated) && (
          <IconButton
            icon="chevron"
            label={`${expanded ? "Collapse" : "Expand"} input preview`}
            hint={`${expanded ? "Collapse" : "Expand"} preview`}
            class={`chat-pending-input-expand${expanded ? " is-expanded" : ""}`}
            aria-expanded={expanded}
            onClick={(event) => {
              // A focused control also keeps the outer live-height clip open.
              event.currentTarget.focus({ preventScroll: true });
              const node = previewElement.current;
              if (node && !prefersReducedMotion()) resizingFrom.current = previewSize(node);
              setExpanded((value) => !value);
            }}
          />
        )}
        {removalStatus === "uncertain" && onCheck && (
          <button
            type="button"
            class="chat-pending-input-check"
            aria-label={checkLabel}
            onClick={onCheck}
          >
            Check
          </button>
        )}
        {!removalStatus && removeLabel && onRemove && (
          <IconButton
            icon="close"
            label={removeLabel}
            hint="Remove queued message"
            class="chat-pending-input-remove"
            disabled={disabled}
            onClick={onRemove}
          />
        )}
      </div>
      {expanded && mayBeTruncated && fullText === undefined && (
        <span class="chat-pending-input-status" role="status">
          {failed ? (
            <>
              Input unavailable. <button onClick={retry}>Retry</button>
            </>
          ) : (
            "Loading input…"
          )}
        </span>
      )}
      {preview !== null && status && (
        <span class="chat-pending-input-status" role="status">
          {status}
        </span>
      )}
    </div>
  );
}
