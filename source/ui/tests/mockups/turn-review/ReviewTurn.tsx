import type { ComponentChildren } from "preact";
import { useEffect, useId, useLayoutEffect, useRef, useState } from "preact/hooks";
import { ResponseHeader } from "../../../chat/prepass/PrepassRows.tsx";
import { Icon, type IconName } from "../../../controls/Icon.tsx";
import "./turn.css";

export type Stage = "prompt" | "inspect" | "warm" | "cold" | "answering" | "answered";
export type LateResult = "pending" | "passed" | "failed";

const modelNames = new Map([["gpt-5.5", "GPT-5.5"]]);
export function TurnHeader({ time }: { time: string }) {
  return (
    <ResponseHeader
      modelNames={modelNames}
      response={{
        modelId: "gpt-5.5",
        reasoningEffort: "medium",
        startedAt: `2026-12-02T${time}:00`,
      }}
    />
  );
}

function WorkRow({ icon, children }: { icon: IconName; children: ComponentChildren }) {
  return (
    <div class="review-row">
      <Icon name={icon} />
      <span>{children}</span>
    </div>
  );
}

const check = {
  pending: {
    label: "1 check running",
    row: "Checking position after history loads…",
    output: "Waiting for older messages",
  },
  passed: {
    label: "Checks passed",
    row: "History loaded · kept its place",
    output: "PASS  remained at the saved paragraph",
  },
  failed: {
    label: "1 check failed",
    row: "History loaded · jumped to latest reply",
    output: "FAIL  expected the saved paragraph; found the latest reply",
  },
};

function readingWork(node: HTMLElement) {
  const selection = window.getSelection();
  return (
    node.contains(document.activeElement) ||
    !!node.querySelector("details[open]") ||
    (selection &&
      !selection.isCollapsed &&
      (node.contains(selection.anchorNode) || node.contains(selection.focusNode)))
  );
}

export function ReviewTurn({ stage, late }: { stage: Stage; late: LateResult }) {
  const activity = useRef<HTMLDivElement>(null);
  const scrolledBack = useRef(false);
  const [open, setOpen] = useState(true);
  const activityId = useId();
  const answering = stage === "answering" || stage === "answered";
  const cold = stage === "cold" || answering;
  const result = check[late];

  useEffect(() => {
    if (answering) return;
    const viewport = activity.current?.closest(".transcript");
    if (!viewport) return;
    const rememberScroll = () => {
      scrolledBack.current = viewport.scrollHeight - viewport.clientHeight - viewport.scrollTop > 8;
    };
    viewport.addEventListener("scroll", rememberScroll);
    return () => viewport.removeEventListener("scroll", rememberScroll);
  }, [answering]);

  // Decide once, before paint. Don't replace the live rows with a new copy: the
  // focused control, selected text and open command output belong to this turn.
  useLayoutEffect(() => {
    if (answering && !scrolledBack.current && activity.current && !readingWork(activity.current))
      setOpen(false);
  }, [answering]);

  return (
    <section class="review-turn" aria-label="Reopen check">
      <div class="message message-user">
        Can you check that reopening a chat actually keeps my place?
      </div>
      <TurnHeader time="10:42" />
      <div class="review-work">
        <div class="review-work-heading">
          {answering ? (
            <button
              class="review-disclosure"
              type="button"
              aria-expanded={open}
              aria-controls={activityId}
              onClick={() => setOpen(!open)}
            >
              <Icon name="chevron" />
              <span>{open ? "Hide work" : "Show work"}</span>
              <span class="review-check-state">· {result.label}</span>
            </button>
          ) : (
            <span class="review-live" role="status">
              <span class="review-live-mark" aria-hidden="true" />
              {stage === "prompt" ? "Starting…" : "Working"}
            </span>
          )}
        </div>
        <div
          id={activityId}
          ref={activity}
          class="review-activity"
          hidden={stage === "prompt" || (answering && !open)}
        >
          <p>I’ll compare a tab that’s still in memory with one that has to reload its history.</p>
          <WorkRow icon="file-read">
            <code>TranscriptNavigationStorage.ts</code>
          </WorkRow>
          <WorkRow icon="file-read">
            <code>useTranscriptNavigation.ts</code>
          </WorkRow>
          {(stage === "warm" || cold) && (
            <>
              <p>
                Both paths use a saved message and offset. I’ll reopen each tab at the same
                paragraph.
              </p>
              <WorkRow icon="terminal">
                <b>Warm reopen</b> · Held its place
              </WorkRow>
            </>
          )}
          {cold && (
            <>
              <WorkRow icon="terminal">
                <b>Cold reopen</b> · Restored on first paint
              </WorkRow>
              <p>
                The cold tab starts in the right place. I’ll check it again after older messages
                load.
              </p>
              <details class="review-test">
                <summary>
                  <Icon name="terminal" />
                  <span>{result.row}</span>
                  <Icon name="chevron" />
                </summary>
                <pre>{`$ npm test -- cold-reopen-stability\n${result.output}`}</pre>
              </details>
            </>
          )}
        </div>
      </div>
      {answering && (
        <div class="message message-assistant review-answer">
          <strong>Both tabs reopened at the saved paragraph.</strong>
          {stage === "answered" && (
            <p>
              The warm tab stayed there. For the cold tab, that was the first frame; the background
              check tests whether it stays put as older messages load.
            </p>
          )}
        </div>
      )}
      {stage === "answered" && late === "failed" && (
        <div class="review-followup" role="status">
          <strong>Correction: only the warm tab kept its place.</strong> The cold tab jumped to the
          latest reply when the older messages finished loading.
        </div>
      )}
    </section>
  );
}
