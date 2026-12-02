import { useLayoutEffect, useRef, useState } from "preact/hooks";
import type { RichMessageBodyProps } from "../../../chat/transcript/TranscriptDisplay.ts";
import { ToolRow } from "../../../chat/transcript/tool-calls/ToolRow.tsx";
import { Icon } from "../../../controls/Icon.tsx";
import { sessions } from "./Scenario.ts";
import "./fold.css";

// In-memory only: unmounting a virtual row must not reset a choice.
const expanded = new Map<string, boolean>();

export function FoldedBody({ sessionId, entry, root, paused }: RichMessageBodyProps) {
  const turn = sessions
    .find((session) => session.id === sessionId)
    ?.turns.find((item) => entry.entryId === `${item.id}-${entry.kind}`);
  const key = `${sessionId}/${turn?.id ?? entry.entryId}`;
  const [open, setOpen] = useState(() => expanded.get(key) ?? false);
  const trigger = useRef<HTMLButtonElement>(null);
  const group = useRef<HTMLDivElement>(null);
  const anchor = useRef<number | null>(null);
  useLayoutEffect(() => {
    const work = group.current;
    const target = anchor.current;
    if (!root || !work || target === null) return;
    anchor.current = null;
    // The virtual transcript measures the changed row and may still be following latest.
    // Anchor to the work's natural top, not the now-sticky button's viewport position.
    const restore = () => {
      root.scrollTop += work.getBoundingClientRect().top - target;
    };
    restore();
    trigger.current?.focus({ preventScroll: true });
    const messages = root.querySelector(".messages");
    if (!messages) return;
    const measured = new ResizeObserver(() => {
      restore();
      measured.disconnect();
    });
    measured.observe(messages);
    return () => measured.disconnect();
  }, [open, root]);
  if (!turn) return null;
  if (entry.kind === "user")
    return (
      <div class="message message-user">
        <div class="message-text">{turn.prompt}</div>
      </div>
    );
  const controls = `work-${sessionId}-${turn.id}`;
  return (
    <div class="folded-body">
      <div class="folded-work" ref={group}>
        <div class="folded-work-heading">
          <button
            ref={trigger}
            class="folded-work-trigger"
            type="button"
            aria-expanded={open}
            aria-controls={controls}
            onClick={(event) => {
              anchor.current = event.currentTarget.getBoundingClientRect().top;
              expanded.set(key, !open);
              setOpen(!open);
            }}
          >
            <Icon name="chevron" />
            <span>Worked for {turn.duration}</span>
          </button>
        </div>
        <div id={controls} class="folded-work-list" hidden={!open}>
          {open &&
            turn.work.map(({ tool, label }) => (
              <ToolRow key={tool.callId} tool={tool} label={label} root={root} paused={paused} />
            ))}
        </div>
      </div>
      <div class="message message-assistant">
        <div class="message-text">{turn.answer}</div>
      </div>
    </div>
  );
}
