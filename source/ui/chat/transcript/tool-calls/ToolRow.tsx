import { useEffect, useLayoutEffect, useRef, useState } from "preact/hooks";
import type { TranscriptToolFacts, ToolCallLabel } from "../../../sessions/transcript/Messages.ts";
import type { ToolDraft } from "../../../sessions/SessionEvents.ts";
import { Icon } from "../../../controls/Icon.tsx";
import { prefersReducedMotion } from "../../../preferences/MotionPreference.ts";
import { useToolRowInteractions } from "./ToolRowInteractions.tsx";
import { presentToolDraft, type DraftPreview } from "./ToolDraftPresentation.ts";
import {
  bridgedDraftTitle,
  clearDraftTitle,
  rememberDraftTitle,
} from "./ToolInspectionPresentation.ts";
import {
  formatElapsedTime,
  toolCallDisplay,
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
  bashDraft,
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
  bashDraft?: ToolDraft | undefined;
} & (
  | { tool: TranscriptToolFacts; label: ToolCallLabel | null; draftRow?: never }
  | { draftRow: DraftToolRowProps; tool?: never; label?: never }
)) {
  const row = useRef<HTMLDivElement>(null);
  const iconButton = useRef<HTMLButtonElement>(null);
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

  const bridgeKey = tool?.callId ?? draftRow?.draft.entryId;
  const isBash = (tool?.name ?? draftRow?.draft.name) === "bash";
  const bridged = bridgeKey && !isBash ? bridgedDraftTitle(bridgeKey) : undefined;
  const hasTool = Boolean(tool);
  const toolClosed = tool?.isClosed ?? false;
  useLayoutEffect(() => {
    if (draftRow && !isBash) {
      rememberDraftTitle(
        draftRow.draft.entryId,
        draftRow.presentation.title,
        draftRow.presentation.detail,
      );
      if (draftRow.draft.callId !== draftRow.draft.entryId)
        rememberDraftTitle(
          draftRow.draft.callId,
          draftRow.presentation.title,
          draftRow.presentation.detail,
        );
    }
    if (hasTool && bridgeKey && !isBash) {
      if (label?.title || toolClosed) clearDraftTitle(bridgeKey);
    }
  }, [bridgeKey, draftRow, hasTool, isBash, label?.title, toolClosed]);
  const effectiveLabel = label?.title
    ? label
    : tool && !tool.isClosed && bridged
      ? { ...label, title: bridged.title, detail: bridged.detail }
      : label;
  const bashPreview =
    draftRow && isBash
      ? draftRow.presentation.preview
      : bashDraft && !toolClosed
        ? presentToolDraft({ ...bashDraft, state: "drafting" }).preview
        : null;
  const codeBashPreview = bashPreview?.style === "code" ? bashPreview : null;
  const showingBashPreview = Boolean(codeBashPreview && !label?.title);
  const bashIdentity = isBash
    ? tool
      ? `${tool.requestId}\u0000${tool.callId}`
      : draftRow
        ? `${draftRow.draft.executionId}\u0000${draftRow.draft.requestId}\u0000${draftRow.draft.callId}`
        : ""
    : "";
  type VisiblePreview = { identity: string; preview: DraftPreview };
  const previousBashPreview = useRef<VisiblePreview | null>(null);
  const [fadingBashPreview, setFadingBashPreview] = useState<VisiblePreview | null>(null);
  useLayoutEffect(() => {
    const previous = previousBashPreview.current;
    previousBashPreview.current =
      showingBashPreview && codeBashPreview
        ? { identity: bashIdentity, preview: codeBashPreview }
        : null;
    if (showingBashPreview || !label?.title || !isBash) setFadingBashPreview(null);
    else if (previous?.identity === bashIdentity && !prefersReducedMotion())
      setFadingBashPreview(previous);
  }, [bashIdentity, codeBashPreview, isBash, label?.title, showingBashPreview]);
  useEffect(() => {
    if (!fadingBashPreview) return;
    const stopForReducedMotion = () => {
      if (prefersReducedMotion()) setFadingBashPreview(null);
    };
    const observer = new MutationObserver(stopForReducedMotion);
    observer.observe(document.documentElement, {
      attributes: true,
      attributeFilter: ["data-reduced-motion"],
    });
    stopForReducedMotion();
    const timer = window.setTimeout(() => setFadingBashPreview(null), 160);
    return () => {
      observer.disconnect();
      window.clearTimeout(timer);
    };
  }, [fadingBashPreview]);
  const outgoingBashPreview =
    label?.title && fadingBashPreview?.identity === bashIdentity ? fadingBashPreview.preview : null;
  const shownBashPreview = showingBashPreview ? codeBashPreview : outgoingBashPreview;
  const showBashPreview = Boolean(shownBashPreview);
  const display = toolCallDisplay(tool?.name, draftRow?.presentation ?? effectiveLabel ?? null, {
    completion,
    kind: draftRow?.presentation.icon,
  });
  const { iconName, iconLabel, title, detail } = display;
  const glyph = <Icon name={iconName} />;
  const mono = display.mono ? " tool-row-mono" : "";
  const titleClass = `tool-row-title${mono}`;
  const inspectLabel = title && iconLabel !== title ? `${iconLabel}: ${title}` : iconLabel;
  const measuredElapsed = tool ? toolElapsedMilliseconds(tool, now, completion) : null;
  const registerInspection = interactions.registerInspection;
  const { requestId, callId, isClosed, outcome, endedAt, name } = tool ?? {};
  useLayoutEffect(() => {
    if (
      !row.current ||
      !iconButton.current ||
      !rowStatus ||
      requestId === undefined ||
      callId === undefined
    )
      return;
    return registerInspection(iconButton.current, {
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

  const open = Boolean(
    tool && iconButton.current && interactions.openAnchor === iconButton.current,
  );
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
      data-bash-preview={showBashPreview || undefined}
      data-bash-preview-fading={Boolean(outgoingBashPreview) || undefined}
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
      data-inspection-open={open || undefined}
    >
      {rail && batchedWithPrevious && next && (
        <span class="tool-row-rail-extension" aria-hidden="true" />
      )}
      {tool && flash && <span class="tool-row-flash" aria-hidden="true" />}
      {tool ? (
        <button
          ref={iconButton}
          type="button"
          class={`tool-row-icon${failed ? " is-failed" : ""}`}
          aria-label={`Inspect ${inspectLabel}`}
          aria-haspopup="dialog"
          aria-expanded={open}
          data-tool-icon={iconName}
          onPointerEnter={(event) => {
            if (event.pointerType !== "touch")
              interactions.openInspection(event.currentTarget, "hover", {
                x: event.clientX,
                y: event.clientY,
              });
          }}
          onPointerLeave={(event) => {
            if (event.pointerType !== "touch") interactions.leaveSource(event.currentTarget);
          }}
          onFocus={(event) => {
            if (event.currentTarget.matches(":focus-visible"))
              interactions.openInspection(event.currentTarget, "focus");
          }}
          onBlur={(event) => interactions.blurSource(event.currentTarget, event.relatedTarget)}
          onClick={(event) => interactions.openInspection(event.currentTarget, "click")}
        >
          {glyph}
        </button>
      ) : (
        <span
          class={`tool-row-icon${failed ? " is-failed" : ""}`}
          aria-label={iconLabel}
          role="img"
          data-tool-icon={iconName}
        >
          {glyph}
        </span>
      )}
      <div class="tool-row-content">
        {isBash && (shownBashPreview || title) ? (
          <span class="tool-row-bash-text">
            {shownBashPreview && shownBashPreview.style === "code" && (
              <span
                class={`${titleClass} tool-row-bash-preview`}
                data-streaming-field="preview"
                aria-hidden={Boolean(outgoingBashPreview) || undefined}
              >
                {shownBashPreview.text}
              </span>
            )}
            {title && (
              <span class={titleClass} data-tool-title="" data-streaming-field="title">
                {title}
              </span>
            )}
          </span>
        ) : title ? (
          <span class={titleClass} data-tool-title="" data-streaming-field="title">
            {title}
          </span>
        ) : null}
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
