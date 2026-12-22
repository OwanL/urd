import { useEffect, useLayoutEffect, useRef, useState } from "preact/hooks";
import { formatLiveDuration } from "./LiveDuration.ts";
import type { QuietPhase } from "./RunActivity.ts";
import type { TranscriptItem } from "./transcript/TranscriptLayout.ts";
import { subscribeToToolRowClock } from "./transcript/tool-calls/ToolRowClock.ts";
import { toolRowStatus } from "./transcript/tool-calls/ToolRowPresentation.ts";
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
  const label =
    phase && executionId && !showingWork(items, start, executionId) ? phase.label : null;
  const startedAt = Date.parse(phase?.startedAt ?? "");
  const tail = items.at(-1);
  const block = tail?.block.id;
  // The generation clock can start before the first text row arrives, and leading
  // whitespace creates a row with no rendered block. Neither interrupts the wait.
  const continuing =
    wait?.executionId === executionId &&
    wait?.label === label &&
    (phase?.awaitingFirstBlock ||
      (wait.startedAt === startedAt && tail?.block.kind === "text" && !tail.block.markdown));
  useLayoutEffect(() => {
    if (continuing) return;
    // Even if the very same phase resumes, require another quiet interval.
    setWait(null);
    if (!label || !executionId) return;
    const timer = window.setTimeout(() => {
      setWait({ executionId, label, startedAt, block });
    }, 320);
    return () => window.clearTimeout(timer);
  }, [label, startedAt, block, executionId, continuing]);

  return (
    wait && (
      <RunActivityIndicator label={wait.label} startedAt={wait.startedAt} block={wait.block} />
    )
  );
}

export function RunActivityIndicator({
  label,
  startedAt,
  block,
}: {
  label: string;
  startedAt?: number;
  block?: string | undefined;
}) {
  const line = useRef<HTMLDivElement>(null);
  const [grouped, setGrouped] = useState(false);
  const [now, setNow] = useState(Date.now);
  const elapsed = startedAt === undefined ? 0 : now - startedAt;
  useEffect(() => {
    if (Number.isFinite(startedAt)) return subscribeToToolRowClock(setNow);
  }, [startedAt]);

  useLayoutEffect(() => {
    const node = line.current!;
    let last = block
      ? node.parentElement?.querySelector(`[data-transcript-block="${CSS.escape(block)}"]`)
      : null;
    while (
      last instanceof HTMLElement &&
      (last.dataset.transcriptKind === "toolCompletion" ||
        last.dataset.transcriptKind === "text") &&
      !last.offsetHeight
    )
      last = last.previousElementSibling;
    // Only extend the rail when the line directly follows the batch.
    const tool =
      last instanceof HTMLElement &&
      Math.abs(last.getBoundingClientRect().bottom - node.getBoundingClientRect().top) < 1
        ? last.querySelector<HTMLElement>(
            '.transcript-block-content > .tool-row[data-batched-with-previous="true"][data-batched-with-next="false"]:last-child',
          )
        : null;
    setGrouped(!!tool);
    tool?.setAttribute("data-wait-rail", "");
    return () => tool?.removeAttribute("data-wait-rail");
  }, [block]);

  // The rail starts one tool row above the caption. Animate the stroke, never the layout.
  const turn = "V30.5 C7.5 37.5 11 41 18 41 H42.5";
  const zone = grouped ? `M7.5 29 ${turn}` : "M9.5 41 h19";
  return (
    <div ref={line} class={`run-activity${grouped ? " is-batched" : ""}`} role="status">
      <svg width="50" height="46" fill="none" aria-hidden="true">
        {grouped && <path stroke="var(--tool-rail)" d={`M7.5 0 ${turn}`} />}
        <path d={zone} stroke="#515e68" stroke-width="1.34" />
        <path class="run-activity-sweep" d={zone} pathLength="100" />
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
