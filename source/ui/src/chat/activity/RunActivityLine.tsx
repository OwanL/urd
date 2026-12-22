import type { RefObject } from "preact";
import { useEffect, useLayoutEffect, useRef, useState } from "preact/hooks";
import { prefersReducedMotion } from "../../preferences/MotionPreference.ts";
import { formatLiveDuration } from "./LiveDuration.ts";
import type { QuietPhase } from "./RunActivity.ts";
import type { TranscriptItem } from "../transcript/viewport/TranscriptLayout.ts";
import { lowerTurn } from "../transcript/tool-calls/ToolRail.tsx";
import { subscribeToToolRowClock } from "../transcript/tool-calls/ToolRowClock.ts";
import { toolRowStatus } from "../transcript/tool-calls/ToolRowPresentation.ts";
import "./run-activity.css";

// The measured phase and the rows actually on screen can change in either order.
function showingWork(items: readonly TranscriptItem[], start: number, executionId: string) {
  for (let i = items.length - 1; i >= start; i--) {
    const { block, row } = items[i]!;
    const { entry, tool, text, preparation } = row.entry;
    if (entry.executionId !== executionId || block.kind === "workedFor") continue;
    if (text?.from.message.role === "assistant" && !text.isClosed && block.markdown) return true;
    if (preparation?.some(({ state }) => state === "running")) return true;
    if (!tool) continue;
    const status = toolRowStatus(tool, block.kind === "toolCompletion");
    // Background calls can outlive a model request or be what the agent is waiting for.
    if (
      status === "pending" ||
      (status === "running" && !tool.background && tool.name !== "ask_user")
    )
      return true;
  }
  return false;
}

interface Wait {
  executionId: string;
  label: string;
  startedAt: number;
  block: string | undefined;
}

export function RunActivityLine({
  phase,
  executionId,
  items,
  start,
}: {
  phase: QuietPhase | null;
  executionId: string | null | undefined;
  items: readonly TranscriptItem[];
  start: number;
}) {
  const [wait, setWait] = useState<Wait | null>(null);
  const [leaving, setLeaving] = useState(true);
  const label =
    phase && executionId && !showingWork(items, start, executionId) ? phase.label : null;
  const startedAt = Date.parse(phase?.startedAt ?? "");
  const tail = items.at(-1);
  const block = tail?.block.id;
  // The generation clock can start before the first text row arrives, and leading
  // whitespace creates a row with no rendered block. Neither interrupts the wait.
  const continuing =
    !leaving &&
    wait?.executionId === executionId &&
    wait?.label === label &&
    (phase?.awaitingFirstBlock ||
      (wait.startedAt === startedAt && tail?.block.kind === "text" && !tail.block.markdown));
  useLayoutEffect(() => {
    if (continuing) return;
    // Even if the very same phase resumes, require another quiet interval.
    setLeaving(true);
    if (!label || !executionId) return;
    const timer = window.setTimeout(() => {
      setWait({ executionId, label, startedAt, block });
      setLeaving(false);
    }, 320);
    return () => window.clearTimeout(timer);
  }, [label, startedAt, block, executionId, continuing]);

  if (!wait) return null;
  return <Activity wait={wait} leaving={leaving} dismiss={setWait} />;
}

function glide(t: number) {
  return t * t * (6 + t * (3 * t - 8));
}

function Activity({
  wait,
  leaving,
  dismiss,
}: {
  wait: Wait;
  leaving: boolean;
  dismiss: (wait: null) => void;
}) {
  const line = useRef<HTMLDivElement>(null);
  const [grouped, setGrouped] = useState(false);
  const [now, setNow] = useState(Date.now);
  const [open, setOpen] = useState(0);
  const progress = useRef(0);
  const anchor = useRef<HTMLElement | null>(null);
  const elapsed = now - wait.startedAt;
  useEffect(() => {
    if (!leaving && Number.isFinite(wait.startedAt)) return subscribeToToolRowClock(setNow);
  }, [wait, leaving]);

  useLayoutEffect(() => {
    const node = line.current!;
    let last = wait.block
      ? node.parentElement?.querySelector(`[data-transcript-block="${CSS.escape(wait.block)}"]`)
      : null;
    while (
      last instanceof HTMLElement &&
      (last.dataset.transcriptKind === "toolCompletion" ||
        last.dataset.transcriptKind === "text") &&
      !last.offsetHeight
    )
      last = last.previousElementSibling;
    // Only extend the rail when the line directly follows the batch.
    anchor.current =
      last instanceof HTMLElement &&
      Math.abs(last.getBoundingClientRect().bottom - node.getBoundingClientRect().top) < 1
        ? last
        : null;
    const tool = anchor.current?.querySelector<HTMLElement>(
      '.transcript-block-content > .tool-row[data-batched-with-previous="true"][data-batched-with-next="false"]:last-child',
    );
    setGrouped(!!tool);
    tool?.setAttribute("data-wait-rail", "");
    return () => tool?.removeAttribute("data-wait-rail");
  }, [wait]);

  useLayoutEffect(() => {
    const node = line.current!;
    const from = progress.current;
    const start = performance.now();
    const previous = anchor.current;
    if (leaving) previous?.setAttribute("data-wait-leaving", "");
    let frame = 0;
    const tick = (now: number) => {
      const t =
        prefersReducedMotion() || (leaving && previous && !previous.isConnected)
          ? 1
          : Math.min(1, Math.max(0, now - start) / (leaving ? 420 : 540));
      const next = from + ((leaving ? 0 : 1) - from) * glide(t);
      // New rows are already live. Keep the outgoing bend attached to its old call
      // and let the arriving content use the same space, not another 30px row.
      if (leaving && previous?.isConnected) {
        const added = Math.max(
          0,
          node.getBoundingClientRect().top - previous.getBoundingClientRect().bottom,
        );
        node.style.setProperty("--arriving", `${added}px`);
      }
      progress.current = next;
      setOpen(next);
      if (t < 1) frame = requestAnimationFrame(tick);
      else if (leaving) dismiss(null);
    };
    tick(start);
    return () => {
      cancelAnimationFrame(frame);
      previous?.removeAttribute("data-wait-leaving");
      node.style.removeProperty("--arriving");
    };
  }, [leaving, dismiss, wait]);

  return (
    <RunActivityIndicator
      label={wait.label}
      line={line}
      grouped={grouped}
      open={open}
      leaving={leaving}
      elapsed={elapsed}
    />
  );
}

export function RunActivityIndicator({
  label,
  line,
  grouped = false,
  open = 1,
  leaving = false,
  elapsed = 0,
}: {
  label: string;
  line?: RefObject<HTMLDivElement | null>;
  grouped?: boolean;
  open?: number;
  leaving?: boolean;
  elapsed?: number;
}) {
  const turn = lowerTurn(open);
  const zone = grouped
    ? `M7.5 ${0.65 + 28.35 * open} ${turn}`
    : `M9.5 ${23 + 18 * open} h${19 * open}`;
  return (
    <div
      ref={line ?? null}
      class={`run-activity${grouped ? " is-batched" : ""}`}
      role="status"
      aria-hidden={leaving || undefined}
      style={{ "--open": open }}
    >
      <svg width="50" height="46" fill="none" aria-hidden="true">
        {grouped && <path stroke="var(--tool-rail)" d={`M7.5 0 ${turn}`} />}
        <g opacity={open}>
          <path d={zone} stroke="#515e68" stroke-width="1.34" />
          <path class="run-activity-sweep" d={zone} pathLength="100" />
        </g>
      </svg>
      <div class="run-activity-caption">
        <span class="run-activity-label">{label}</span>
        {elapsed >= 3_000 && (
          <span class="run-activity-time" role="timer" aria-live="off">
            {formatLiveDuration(elapsed)}
          </span>
        )}
      </div>
    </div>
  );
}
