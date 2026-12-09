import { useEffect, useLayoutEffect, useRef, useState } from "preact/hooks";
import type { TranscriptToolFacts, ToolCallLabel } from "../../../sessions/transcript/Messages.ts";
import type { ToolDraft } from "../../../sessions/SessionEvents.ts";
import { Icon } from "../../../controls/Icon.tsx";
import { toolCallIcons, toolCallKind } from "../../ToolCallIcons.ts";
import { prefersReducedMotion } from "../../../preferences/MotionPreference.ts";
import { useToolRowInteractions } from "./ToolRowInteractions.tsx";
import type { presentToolDraft } from "./ToolDraftPresentation.ts";
import {
  formatElapsedTime,
  toolElapsedMilliseconds,
  toolRowStatus,
  type ToolRowStatus,
} from "./ToolRowPresentation.ts";
import { subscribeToToolRowClock } from "./ToolRowClock.ts";
import "./tool-row.css";

const statusLabels: Record<ToolRowStatus | "drafted" | "drafting", string> = {
  drafted: "Drafted",
  drafting: "Drafting",
  completed: "Completed",
  failed: "Failed",
  cancelled: "Cancelled",
  interrupted: "Interrupted",
  unknown: "Unknown",
  "not-run": "Not run",
  pending: "Pending",
  running: "Running",
};

interface DraftToolRowProps {
  draft: ToolDraft;
  presentation: ReturnType<typeof presentToolDraft>;
  batchedWithPrevious: boolean;
  batchedWithNext: boolean;
}

export function ToolRow({
  tool,
  label,
  draftRow,
  completion = false,
  batchContinues = false,
  root,
  paused,
  motion = false,
  enter = false,
}: {
  root: HTMLElement | null;
  motion?: boolean;
  enter?: boolean;
  paused: boolean;
  completion?: boolean;
  batchContinues?: boolean;
} & (
  | { tool: TranscriptToolFacts; label: ToolCallLabel | null; draftRow?: never }
  | { draftRow: DraftToolRowProps; tool?: never; label?: never }
)) {
  const row = useRef<HTMLDivElement>(null);
  const interactions = useToolRowInteractions();
  const [now, setNow] = useState(() => Date.now());
  const rowStatus = tool ? toolRowStatus(tool, completion) : null;
  const status = rowStatus ?? (draftRow?.draft.state === "drafting" ? "drafting" : "drafted");
  const batchedWithPrevious = draftRow?.batchedWithPrevious ?? tool?.batchedWithPrevious ?? false;
  const next = draftRow?.batchedWithNext ?? (batchContinues || (tool?.batchedWithNext ?? false));
  const previous = useRef({ status, next });
  const [flash, setFlash] = useState(false);
  const [rail, setRail] = useState(() => motion && enter && batchedWithPrevious);
  useLayoutEffect(() => {
    const old = previous.current;
    previous.current = { status, next };
    if (prefersReducedMotion()) return;
    if (motion && !old.next && next) setRail(true);
    if (old.status === "running" && status !== "running" && status !== "pending") setFlash(true);
  }, [status, next, motion]);
  useEffect(() => {
    if (!flash && !rail) return;
    const timer = window.setTimeout(() => {
      setFlash(false);
      setRail(false);
    }, 400);
    return () => window.clearTimeout(timer);
  }, [flash, rail]);
  const running = status === "running";
  const failed = status === "failed";
  useEffect(() => {
    const node = row.current;
    if (!running || paused || !node || !root) return;
    function startClock() {
      setNow(Date.now());
      return subscribeToToolRowClock(setNow);
    }
    if (typeof IntersectionObserver === "undefined") return startClock();

    let watching = true;
    let stopClock: (() => void) | undefined;
    const observer = new IntersectionObserver(
      ([intersection]) => {
        if (!watching) return;
        if (intersection?.isIntersecting) {
          stopClock ??= startClock();
        } else {
          stopClock?.();
          stopClock = undefined;
        }
      },
      { root },
    );
    observer.observe(node);
    return () => {
      watching = false;
      observer.disconnect();
      stopClock?.();
    };
  }, [paused, root, running]);

  const presentation = draftRow?.presentation ?? label;
  const kind = draftRow?.presentation.icon ?? toolCallKind(tool?.name, label?.icon);
  const isAskUser = kind === "askUser";
  const glyphInfo = toolCallIcons[kind];
  const iconName = completion ? "return" : glyphInfo.name;
  const iconLabel = completion ? "Returned tool output" : glyphInfo.label;
  const glyph = <Icon name={iconName} />;
  const title = isAskUser
    ? "Question"
    : (presentation?.title ?? (kind === "generic" ? (tool?.name ?? "Tool") : ""));
  const detail = isAskUser ? null : (presentation?.detail ?? null);
  const mono = !isAskUser && (kind === "terminal" || kind === "generic") ? " tool-row-mono" : "";
  const titleClass = `tool-row-title${mono}`;
  const inspectLabel = title && iconLabel !== title ? `${iconLabel}: ${title}` : iconLabel;
  const measuredElapsed = tool ? toolElapsedMilliseconds(tool, now, completion) : null;
  const registerInspection = interactions.registerInspection;
  const { requestId, callId, isClosed, outcome, endedAt, name } = tool ?? {};
  useLayoutEffect(() => {
    if (!row.current || !rowStatus || requestId === undefined || callId === undefined) return;
    return registerInspection(row.current, {
      requestId,
      callId,
      returned: completion,
      label: iconLabel,
      iconName,
      toolName: name ?? null,
      target: title || null,
      status: rowStatus,
      elapsedMs: measuredElapsed,
      payloadFinished: Boolean(isClosed && outcome !== null),
      resultStamp: JSON.stringify([isClosed, outcome, endedAt]),
    });
  }, [
    callId,
    completion,
    endedAt,
    iconLabel,
    iconName,
    isClosed,
    measuredElapsed,
    name,
    outcome,
    registerInspection,
    requestId,
    rowStatus,
    title,
  ]);

  const open = Boolean(tool && row.current && interactions.openAnchor === row.current);
  const timeText = draftRow
    ? `${draftRow.draft.argumentBytes.toLocaleString()} B`
    : measuredElapsed === null
      ? null
      : formatElapsedTime(measuredElapsed);
  const showStatus = status !== "completed" && !running;
  const showBackground = tool?.background && !completion;
  const rowClass = [
    "tool-row is-call-row",
    draftRow ? "is-draft" : "",
    status === "drafting" ? "is-drafting" : "",
    batchedWithPrevious || next ? "is-batched" : "",
  ]
    .filter(Boolean)
    .join(" ");

  return (
    <div
      ref={row}
      class={rowClass}
      data-rail-draw={rail}
      data-tool-row-kind={draftRow ? "draft" : completion ? "completion" : "call"}
      data-tool-name={tool?.name ?? draftRow?.draft.name ?? ""}
      data-tool-request-id={tool?.requestId}
      data-tool-call-id={tool?.callId}
      data-tool-outcome={tool && (tool.outcome ?? "")}
      data-tool-status={tool && status}
      data-tool-background={tool?.background}
      data-batched-with-previous={batchedWithPrevious}
      data-batched-with-next={next}
      tabIndex={tool ? 0 : undefined}
      aria-label={tool ? `Inspect ${inspectLabel}, ${statusLabels[status]}` : undefined}
      aria-haspopup={tool ? "dialog" : undefined}
      aria-expanded={tool ? open : undefined}
      data-inspection-open={open || undefined}
      onPointerEnter={
        tool
          ? (event) => {
              if (event.pointerType !== "touch")
                interactions.scheduleInspection(event.currentTarget);
            }
          : undefined
      }
      onPointerLeave={
        tool
          ? (event) => {
              if (event.pointerType !== "touch") interactions.leaveSource(event.currentTarget);
            }
          : undefined
      }
      onPointerUp={
        tool
          ? (event) => {
              if (event.pointerType === "touch")
                interactions.openInspection(event.currentTarget, "touch");
            }
          : undefined
      }
      onFocus={
        tool
          ? (event) => {
              if (event.currentTarget.matches(":focus-visible"))
                interactions.openInspection(event.currentTarget, "focus");
            }
          : undefined
      }
      onBlur={
        tool
          ? (event) => interactions.blurSource(event.currentTarget, event.relatedTarget)
          : undefined
      }
    >
      {rail && batchedWithPrevious && next && (
        <span class="tool-row-rail-extension" aria-hidden="true" />
      )}
      {tool && flash && <span class="tool-row-flash" aria-hidden="true" />}
      <span
        class={`tool-row-icon${failed ? " is-failed" : ""}`}
        aria-label={draftRow ? iconLabel : undefined}
        role={draftRow ? "img" : undefined}
        data-tool-icon={iconName}
      >
        {glyph}
      </span>
      <div class="tool-row-content">
        {title && (
          <span class={titleClass} data-tool-title="" data-streaming-field="title">
            {title}
          </span>
        )}
        {detail !== null && (
          <span class={`tool-row-detail${mono}`} title={detail} data-streaming-field="detail">
            {detail}
          </span>
        )}
      </div>
      {(showStatus || showBackground || timeText !== null) && (
        <span class="tool-row-trailing">
          {showStatus && (
            <span class={`tool-row-status${failed ? " is-failed" : ""}`}>
              {statusLabels[status]}
            </span>
          )}
          {showBackground && (
            <span
              class="tool-row-background"
              role="img"
              aria-label="Background call"
              title="Background call"
            >
              <Icon name="background" />
            </span>
          )}
          {timeText !== null && (
            <span class="tool-row-time" title={draftRow ? undefined : `Duration: ${timeText}`}>
              {timeText}
            </span>
          )}
        </span>
      )}
    </div>
  );
}
