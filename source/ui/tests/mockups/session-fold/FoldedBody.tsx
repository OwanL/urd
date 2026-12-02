import { useLayoutEffect, useRef, useState } from "preact/hooks";
import type { RichMessageBodyProps } from "../../../chat/transcript/TranscriptDisplay.ts";
import { ToolRow } from "../../../chat/transcript/tool-calls/ToolRow.tsx";
import { Icon } from "../../../controls/Icon.tsx";
import { sessions } from "./Scenario.ts";
import "./fold.css";

// In-memory only: unmounting a virtual row must not reset a choice.
const expanded = new Map<string, boolean>();

// The virtual transcript may pin to latest both when it writes the row geometry
// and when the browser measures it. Hold the work's natural top, not its sticky
// header, through both steps. A reader's own scroll always takes precedence.
function holdWorkPosition(
  root: HTMLElement,
  work: HTMLElement,
  top: number,
  motion: Animation | null,
) {
  const messages = root.querySelector(".messages");
  if (!messages) return;
  const restore = () => {
    root.scrollTop += work.getBoundingClientRect().top - top;
  };
  const anchorLayout = () => {
    restore();
    if (!motion || motion.playState === "finished") releaseAfterLayout();
  };
  let measured = new ResizeObserver(anchorLayout);
  const layout = new MutationObserver(() => {
    anchorLayout();
    // A row commit can reattach the viewport's own latest-pin observer. Take
    // our next measurement after that pin, even if the final height is unchanged.
    measured.disconnect();
    measured = new ResizeObserver(anchorLayout);
    measured.observe(messages, { box: "border-box" });
  });
  const intent = new AbortController();
  let frame = 0;
  function releaseAfterLayout() {
    // A final row measure can write the transcript extent in this frame and
    // deliver its resize in the next. Wait for a quiet paint before detaching.
    cancelAnimationFrame(frame);
    frame = requestAnimationFrame(() => {
      frame = requestAnimationFrame(release);
    });
  }
  function release() {
    layout.disconnect();
    measured.disconnect();
    intent.abort();
    cancelAnimationFrame(frame);
    if (motion) motion.onfinish = null;
  }
  restore();
  layout.observe(messages, { attributes: true, attributeFilter: ["style"] });
  measured.observe(messages, { box: "border-box" });
  for (const event of ["wheel", "pointerdown", "keydown"])
    root.addEventListener(event, release, { passive: true, signal: intent.signal });
  if (motion) motion.onfinish = releaseAfterLayout;
  return release;
}

export function FoldedBody({ sessionId, entry, root, paused }: RichMessageBodyProps) {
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
            <Icon name="chevron" />
            <span>Worked for {turn.duration}</span>
          </button>
        </div>
        <div id={controls} class="folded-work-reveal" ref={reveal} hidden={!open}>
          {open && (
            <div class="folded-work-list">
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
