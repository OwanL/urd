import { createContext } from "preact";
import { useContext, useLayoutEffect, useRef, useState } from "preact/hooks";
import type { RichMessageBodyProps } from "../../../chat/transcript/TranscriptDisplay.ts";
import { ToolRow } from "../../../chat/transcript/tool-calls/ToolRow.tsx";
import { Icon } from "../../../controls/Icon.tsx";
import { holdWorkPosition } from "./holdWorkPosition.ts";
import { sessions, type Turn } from "./Scenario.ts";
import "./fold.css";

// In-memory only: unmounting a virtual row must not reset a choice.
const expanded = new Map<string, boolean>();

export type FoldLabelProps = { open: boolean; duration: string; work: Turn["work"] };

export function WorkedForLabel({ duration }: FoldLabelProps) {
  return (
    <>
      <Icon name="chevron" />
      <span>Worked for {duration}</span>
    </>
  );
}

export const FoldLabelContext = createContext(WorkedForLabel);

export function FoldedBody({ sessionId, entry, root, paused }: RichMessageBodyProps) {
  const Label = useContext(FoldLabelContext);
  const turn = sessions
    .find((session) => session.id === sessionId)
    ?.turns.find((item) => entry.entryId === `${item.id}-${entry.kind}`);
  const key = `${sessionId}/${turn?.id ?? entry.entryId}`;
  const [open, setOpen] = useState(() => expanded.get(key) ?? false);
  const trigger = useRef<HTMLButtonElement>(null);
  const group = useRef<HTMLDivElement>(null);
  const reveal = useRef<HTMLDivElement>(null);
  const anchor = useRef<number | null>(null);
  useLayoutEffect(() => {
    const work = group.current;
    const target = anchor.current;
    const panel = reveal.current;
    if (!root || !work || !panel || target === null || paused) return;
    anchor.current = null;
    const height = panel.getBoundingClientRect().height;
    const motion =
      open && !matchMedia("(prefers-reduced-motion: reduce)").matches
        ? panel.animate([{ height: "0px" }, { height: `${height}px` }], {
            duration: Math.min(230, 145 + height / 8),
            easing: "cubic-bezier(.25,.1,.25,1)",
          })
        : null;

    const release = holdWorkPosition(root, work, target, motion);
    trigger.current?.focus({ preventScroll: true });
    return () => {
      release?.();
      motion?.cancel();
    };
  }, [open, paused, root]);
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
            <Label open={open} duration={turn.duration} work={turn.work} />
          </button>
        </div>
        <div id={controls} class="folded-work-reveal" ref={reveal} hidden={!open}>
          {open && (
            <div
              class="folded-work-list"
              onPointerEnterCapture={(event) => {
                // In this study, passing over a call must not schedule an inspection.
                // Click and keyboard activation still go to the native tool row.
                if (event.target instanceof Element && event.target.matches("button.tool-row-icon"))
                  event.stopPropagation();
              }}
            >
              {turn.work.map(({ tool, label }) => (
                <ToolRow key={tool.callId} tool={tool} label={label} root={root} paused={paused} />
              ))}
            </div>
          )}
        </div>
      </div>
      <div class="message message-assistant">
        <div class="message-text">{turn.answer}</div>
      </div>
    </div>
  );
}
