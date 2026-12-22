import { render } from "preact";
import { useState } from "preact/hooks";
import "../../src/base.css";
import { ChatFrame } from "../transcript-fold/ChatFrame.tsx";
import { sessions } from "../session-fold/Scenario.ts";
import { StudyBody, StudyContext, type Design } from "./StudyBody.tsx";
import "./studio.css";

const choices = [
  { id: "footnote", letter: "A", name: "Footnote" },
  { id: "peek", letter: "B", name: "Peek" },
  { id: "sidecar", letter: "C", name: "Sidecar" },
] as const;
const url = new URL(location.href);
const initialDesign =
  choices.find(({ id }) => id === url.searchParams.get("design"))?.id ?? "footnote";
const sample = sessions[1]!;
const owner = "preview.work-studies.v1";

function Studio() {
  const [design, setDesign] = useState<Design>(initialDesign);
  const [inspecting, setInspecting] = useState(
    () =>
      new Map<string, string>(
        url.searchParams.get("example") === "open" ? [[sample.id, sample.turns[0]!.id]] : [],
      ),
  );
  function choose(id: Design) {
    const next = new URL(location.href);
    next.searchParams.set("design", id);
    history.replaceState(null, "", next);
    setDesign(id);
  }
  function toggle(sessionId: string, turnId: string) {
    setInspecting((previous) => {
      const next = new Map(previous);
      if (previous.get(sessionId) === turnId) next.delete(sessionId);
      else next.set(sessionId, turnId);
      return next;
    });
  }
  return (
    <div class="study-studio" data-design={design}>
      <header class="study-tools">
        <span class="study-title">Work designs</span>
        <div class="study-picker" role="group" aria-label="Compare work designs">
          {choices.map(({ id, letter, name }) => (
            <button
              type="button"
              key={id}
              data-design-choice={id}
              aria-pressed={id === design}
              onClick={() => choose(id)}
            >
              <span class="study-letter">{letter}</span> {name}
            </button>
          ))}
        </div>
      </header>
      <ChatFrame busy={false} waiting={false}>
        <StudyContext.Provider value={{ design, inspecting, toggle }}>
          {sample.turns.map((turn) => (
            <StudyBody key={turn.id} sessionId={sample.id} turn={turn} />
          ))}
        </StudyContext.Provider>
      </ChatFrame>
    </div>
  );
}

const root = document.getElementById("app")!;
if (
  Object.keys(sessionStorage).some((key) => key.startsWith("urd.")) &&
  !sessionStorage.getItem(owner)
) {
  root.textContent = "Open this preview on its own loopback port, separate from your workspace.";
} else {
  sessionStorage.setItem(owner, "1");
  if (!location.hash) history.replaceState(null, "", `#${sample.id}`);
  render(<Studio />, root);
}
