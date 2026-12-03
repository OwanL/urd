import { createContext } from "preact";
import { useContext } from "preact/hooks";
import type { Turn } from "../session-fold/Scenario.ts";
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

export function StudyBody({ sessionId, turn }: { sessionId: string; turn: Turn }) {
  const { design, inspecting, toggle } = useContext(StudyContext);
  const open = inspecting.get(sessionId) === turn.id;
  const Surface = designs[design];
  return (
    <div class="study-turn">
      <div class="message message-user">
        <div class="message-text">{turn.prompt}</div>
      </div>
      <Surface
        turn={turn}
        sessionId={sessionId}
        root={null}
        paused={false}
        open={open}
        onToggle={() => toggle(sessionId, turn.id)}
      />
    </div>
  );
}
