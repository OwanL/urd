import type { RefObject } from "preact";
import { useRef, useState } from "preact/hooks";
import { ResponseHeader } from "../../src/chat/prepass/PrepassRows.tsx";
import { Icon } from "../../src/controls/Icon.tsx";
import { EntryBrowser } from "./EntryBrowser.tsx";
import { ENTRY_COUNT, FAILED_INDEX, phases } from "./Trace.ts";
import "./turn.css";

export type Layout = "inline" | "outline" | "inspector";
const modelNames = new Map([["gpt-5.5", "GPT-5.5"]]);

function PhaseOutline() {
  const [selected, setSelected] = useState<number | null>(null);
  const list = useRef<HTMLOListElement>(null);
  const back = useRef<HTMLButtonElement>(null);
  const phase = selected === null ? undefined : phases[selected];
  if (phase)
    return (
      <div class="phase-entries">
        <div class="phase-heading">
          <button
            class="phase-back"
            ref={back}
            onClick={() => {
              setSelected(null);
              requestAnimationFrame(() =>
                list.current?.querySelectorAll("button")[selected!]?.focus({ preventScroll: true }),
              );
            }}
          >
            <Icon name="chevron" />
            Phases
          </button>
          <strong>{phase.title}</strong>
        </div>
        <EntryBrowser
          start={phase.start}
          count={phase.count}
          initialIndex={containsFailure(phase) ? FAILED_INDEX : phase.start}
        />
      </div>
    );
  return (
    <ol class="phase-list" ref={list}>
      {phases.map((item, index) => (
        <li key={item.start}>
          <button
            type="button"
            onClick={() => {
              setSelected(index);
              requestAnimationFrame(() => back.current?.focus({ preventScroll: true }));
            }}
          >
            <span class="phase-number" aria-hidden="true">
              {String(index + 1).padStart(2, "0")}
            </span>
            <span class="phase-description">
              <strong>{item.title}</strong>
              <span>{item.detail}</span>
            </span>
            <span class="phase-total">
              {containsFailure(item) && <span class="phase-issue">1 failed · </span>}
              {item.count.toLocaleString("en-US")}
              <span class="visually-hidden"> entries</span>
            </span>
            <Icon name="chevron" />
          </button>
        </li>
      ))}
    </ol>
  );
}

function containsFailure(phase: { start: number; count: number }) {
  return FAILED_INDEX >= phase.start && FAILED_INDEX < phase.start + phase.count;
}

function InlineLog() {
  const [jump, setJump] = useState(0);
  return (
    <div class="inline-log">
      <div class="inline-heading">
        <span>Chronological log</span>
        <button type="button" class="failure-jump" onClick={() => setJump((n) => n + 1)}>
          Jump to failure
        </button>
      </div>
      <EntryBrowser key={jump} initialIndex={jump ? FAILED_INDEX : ENTRY_COUNT - 1} />
    </div>
  );
}

export function ReviewTurn({
  layout,
  open,
  trigger,
  onToggle,
}: {
  layout: Layout;
  open: boolean;
  trigger: RefObject<HTMLButtonElement | null>;
  onToggle: () => void;
}) {
  const inspector = layout === "inspector";
  return (
    <section class="review-turn" aria-label="Reopen check">
      <div class="message message-user">Can you check that reopening a chat keeps my place?</div>
      <ResponseHeader
        modelNames={modelNames}
        response={{
          modelId: "gpt-5.5",
          reasoningEffort: "medium",
          startedAt: "2026-12-02T10:42:00",
        }}
      />
      <button
        class={`work-trigger is-${layout}`}
        type="button"
        ref={trigger}
        aria-expanded={open}
        aria-controls={
          inspector && !open ? undefined : inspector ? "work-inspector" : "work-inline"
        }
        onClick={onToggle}
      >
        <Icon name={inspector ? "background" : "chevron"} />
        <span>
          {inspector
            ? open
              ? "Close inspector"
              : "Inspect work"
            : open
              ? "Hide work"
              : "Show work"}
        </span>
        <span class="trigger-count">{ENTRY_COUNT.toLocaleString("en-US")} entries</span>
      </button>
      {!inspector && (
        <div id="work-inline" hidden={!open}>
          {open && (layout === "outline" ? <PhaseOutline /> : <InlineLog />)}
        </div>
      )}
      <div class="message message-assistant">
        <strong>Only the warm tab kept its place.</strong> The cold tab opened at the saved
        paragraph, then jumped to the latest reply when older messages finished loading.
      </div>
    </section>
  );
}
