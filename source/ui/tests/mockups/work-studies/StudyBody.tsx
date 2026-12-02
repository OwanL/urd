import { createContext } from "preact";
import { useContext, useLayoutEffect, useRef } from "preact/hooks";
import type { RichMessageBodyProps } from "../../../chat/transcript/TranscriptDisplay.ts";
import { holdWorkPosition } from "../session-fold/holdWorkPosition.ts";
import { sessions } from "../session-fold/Scenario.ts";
import { Footnote } from "./Footnote.tsx";
import { Peek } from "./Peek.tsx";
import { Sidecar } from "./Sidecar.tsx";

export const designs = { footnote: Footnote, peek: Peek, sidecar: Sidecar };
export type Design = keyof typeof designs;
export const StudyContext = createContext<{
  design: Design;
  inspecting: ReadonlyMap<string, string>;
  toggle: (sessionId: string, turnId: string) => void;
}>({ design: "footnote", inspecting: new Map(), toggle: () => {} });

export function StudyBody({ sessionId, entry, root, paused }: RichMessageBodyProps) {
  const { design, inspecting, toggle } = useContext(StudyContext);
  const turn = sessions
    .find((s) => s.id === sessionId)
    ?.turns.find((t) => entry.entryId === `${t.id}-${entry.kind}`);
  const open = turn !== undefined && inspecting.get(sessionId) === turn.id;
  const anchor = useRef<{ button: HTMLButtonElement; top: number } | null>(null);
  useLayoutEffect(() => {
    const saved = anchor.current;
    anchor.current = null;
    if (paused || !root || !saved?.button.isConnected) return;
    const id = saved.button.getAttribute("aria-controls");
    const panel = id ? document.getElementById(id) : null;
    // Only the single-card peek changes the answer's position. Ease that short
    // distance; don't slide a whole notebook of calls across the transcript.
    const motion =
      design === "peek" && open && panel && !matchMedia("(prefers-reduced-motion: reduce)").matches
        ? panel.animate(
            [
              { height: "0px", marginBottom: "0px" },
              {
                height: `${panel.offsetHeight}px`,
                marginBottom: getComputedStyle(panel).marginBottom,
              },
            ],
            { duration: 155, easing: "cubic-bezier(.24,.12,.24,1)" },
          )
        : null;
    const release = holdWorkPosition(root, saved.button, saved.top, motion);
    return () => {
      release?.();
      motion?.cancel();
    };
  }, [open, root, paused, design]);
  if (!turn) return null;
  if (entry.kind === "user")
    return (
      <div class="message message-user">
        <div class="message-text">{turn.prompt}</div>
      </div>
    );
  const Surface = designs[design];
  return (
    <Surface
      turn={turn}
      sessionId={sessionId}
      root={root}
      paused={paused}
      open={open}
      onToggle={(button) => {
        if (design !== "sidecar")
          anchor.current = { button, top: button.getBoundingClientRect().top };
        toggle(sessionId, turn.id);
      }}
    />
  );
}
