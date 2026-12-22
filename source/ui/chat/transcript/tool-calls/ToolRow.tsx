import { useEffect, useRef, useState } from "preact/hooks";
import type { ToolCallLabel, TranscriptToolFacts } from "../../../sessions/transcript/Messages.ts";
import type { ToolDraft } from "../../../sessions/SessionEvents.ts";
import { Icon } from "../../../controls/Icon.tsx";
import { BackgroundCallIcon } from "../../BackgroundCallIcon.tsx";
import { ToolInspectionButton } from "./ToolInspectionButton.tsx";
import type { presentToolDraft } from "./ToolDraftPresentation.ts";
import {
  commandArguments,
  formatElapsedTime,
  toolCallDisplay,
  toolElapsedMilliseconds,
  toolRowStatus,
  type ToolRowLabel,
  toolStatusLabels,
} from "./ToolRowPresentation.ts";
import { subscribeToToolRowClock } from "./ToolRowClock.ts";
import { ToolRail } from "./ToolRail.tsx";
import "./tool-row.css";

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
  joinsPrevious,
  batchContinues,
  root,
  paused,
}: {
  root: HTMLElement | null;
  paused: boolean;
  completion?: boolean;
  joinsPrevious?: boolean;
  batchContinues?: boolean;
} & (
  | { tool: TranscriptToolFacts; label: ToolCallLabel | ToolRowLabel | null; draftRow?: never }
  | { draftRow: DraftToolRowProps; tool?: never; label?: never }
)) {
  const row = useRef<HTMLDivElement>(null);
  const [now, setNow] = useState(() => Date.now());
  const rowStatus = tool ? toolRowStatus(tool, completion) : null;
  const status = rowStatus ?? (draftRow?.draft.state === "drafting" ? "drafting" : "drafted");
  const batchedWithPrevious =
    draftRow?.batchedWithPrevious ?? joinsPrevious ?? tool?.batchedWithPrevious ?? false;
  const next = draftRow?.batchedWithNext ?? batchContinues ?? tool?.batchedWithNext ?? false;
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

  const display = toolCallDisplay(tool?.name, draftRow?.presentation ?? label ?? null, {
    completion,
    kind: draftRow?.presentation.icon,
  });
  const { iconName, iconLabel } = display;
  const title = draftRow && display.kind === "terminal" ? iconLabel : display.title;
  const inspectLabel = title && iconLabel !== title ? `${iconLabel}: ${title}` : iconLabel;
  const measuredElapsed = tool ? toolElapsedMilliseconds(tool, now, completion) : null;
  const timeText = draftRow
    ? `${draftRow.draft.argumentBytes.toLocaleString()} B`
    : measuredElapsed === null
      ? null
      : formatElapsedTime(measuredElapsed);
  const showStatus = status !== "completed" && !running;
  const showRunning = running && !paused && display.kind !== "askUser";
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
      data-tool-row-kind={draftRow ? "draft" : completion ? "completion" : "call"}
      data-tool-call-id={tool?.callId}
      data-tool-status={tool && status}
      data-tool-background={tool?.background}
      data-batched-with-previous={batchedWithPrevious}
      data-batched-with-next={next}
    >
      {(batchedWithPrevious || next) && <ToolRail previous={batchedWithPrevious} next={next} />}
      {tool && rowStatus ? (
        <ToolInspectionButton
          tool={tool}
          className={`tool-row-icon${failed ? " is-failed" : ""}`}
          inspectLabel={inspectLabel}
          label={iconLabel}
          iconName={iconName}
          target={title || null}
          status={rowStatus}
          elapsedMs={measuredElapsed}
          returned={completion}
        />
      ) : (
        <StaticToolIcon display={display} />
      )}
      <ToolRowContent display={display} title={title} />
      {(showStatus || showRunning || showBackground || timeText !== null) && (
        <span class="tool-row-trailing">
          {showRunning && <span class="activity-dot" role="img" aria-label="Running" />}
          {showStatus && (
            <span class={`tool-row-status${failed ? " is-failed" : ""}`}>
              {toolStatusLabels[status]}
            </span>
          )}
          {showBackground && <BackgroundCallIcon className="tool-row-background" />}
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

type ToolDisplay = ReturnType<typeof toolCallDisplay>;

export function ToolRowPreview({
  name,
  label,
  running,
}: {
  name: string;
  label: ToolCallLabel | null;
  running: boolean;
}) {
  const display = toolCallDisplay(name, label);
  return (
    <div class="tool-row is-preview">
      <StaticToolIcon display={display} prefix={running ? "Running tool: " : "Last tool: "} />
      <ToolRowContent display={display} title={display.title || display.iconLabel} />
    </div>
  );
}

function StaticToolIcon({ display, prefix = "" }: { display: ToolDisplay; prefix?: string }) {
  return (
    <span
      class="tool-row-icon"
      aria-label={prefix + display.iconLabel}
      role="img"
      data-tool-icon={display.iconName}
    >
      <Icon name={display.iconName} />
    </span>
  );
}

function ToolRowContent({ display, title }: { display: ToolDisplay; title: string }) {
  const { kind, detail } = display;
  const args = kind === "terminal" && detail === null ? commandArguments(title) : "";
  const mono = display.mono ? " tool-row-mono" : "";
  return (
    <div class="tool-row-content">
      {title && (
        <span class={`tool-row-title${mono}`} data-tool-title="">
          {args ? title.slice(0, -args.length) : title}
          {args && <span class="tool-row-arguments">{args}</span>}
        </span>
      )}
      {detail !== null && (
        <span class={`tool-row-detail${mono}`} title={detail}>
          {detail}
        </span>
      )}
    </div>
  );
}
