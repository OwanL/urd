import { render } from "preact";
import { useState } from "preact/hooks";
import "../../../base.css";
import { TranscriptResourceBudget } from "../../../chat/TranscriptResourceBudget.ts";
import type { TranscriptDisplay } from "../../../chat/transcript/TranscriptDisplay.ts";
import { MarkdownClient } from "../../../markdown-rendering/MarkdownClient.ts";
import { ProviderClient } from "../../../providers/ProviderClient.ts";
import { Workspace } from "../../../workspace/Workspace.tsx";
import { installPreviewServer } from "../session-fold/PreviewServer.ts";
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
const sample = sessions[1]!; // The short release review fits on one screen in all three studies.
const client = new ProviderClient(url);
const display: TranscriptDisplay = {
  MessageBody: StudyBody,
  client: new MarkdownClient(url),
  formattedBodies: new TranscriptResourceBudget({
    retained: 24,
    concurrent: 4,
    estimatedBytes: 4 * 1024 * 1024,
  }),
  retainedPieces: 100,
  retainedTabs: 3,
  release: (work) => void work,
};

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
      <StudyContext.Provider value={{ design, inspecting, toggle }}>
        <Workspace providerClient={client} transcript={display} />
      </StudyContext.Provider>
    </div>
  );
}

const root = document.getElementById("app")!;
const owner = "preview.work-studies.v1";
if (
  Object.keys(sessionStorage).some((key) => key.startsWith("urd.")) &&
  !sessionStorage.getItem(owner)
) {
  root.textContent = "Open this preview on its own loopback port, separate from your workspace.";
} else {
  sessionStorage.setItem(owner, "1");
  if (!location.hash) history.replaceState(null, "", `#${sample.id}`);
  installPreviewServer();
  render(<Studio />, root);
}
