import { render } from "preact";
import { useMemo, useState } from "preact/hooks";
import { TranscriptViewport } from "../../../../src/chat/transcript/viewport/TranscriptViewport.tsx";
import { SessionClient } from "../../../../src/sessions/SessionClient.ts";
import type { ToolDraft } from "../../../../src/sessions/SessionEvents.ts";
import type {
  TranscriptPosition,
  TranscriptWindow,
} from "../../../../src/sessions/transcript/TranscriptProtocol.ts";
import { textRowAndBlock, transcriptWindow } from "../TranscriptFixtureData.ts";
import "../../../../src/base.css";

const client = new SessionClient(new URL(location.origin));
const tail = { kind: "tail" } as const;
const history = Array.from({ length: 40 }, (_, index) =>
  textRowAndBlock(index, `Earlier context ${index + 1}: keep this reading position.`, 1),
);
const window = transcriptWindow(
  history.map(({ row }) => row),
  history.map(({ block }) => block),
  1,
);

function draft(entryId: string, order: number, state: ToolDraft["state"]): ToolDraft {
  const head = JSON.stringify({ path: `${entryId}.txt`, content: `${entryId} latest payload` });
  return {
    session: "session",
    boot: "boot",
    version: 1,
    executionId: "execution",
    requestId: "request",
    callId: entryId,
    entryId,
    name: "write",
    order,
    state,
    argumentBytes: head.length,
    head,
    tail: "",
  };
}

function Fixture() {
  const [aState, setAState] = useState<ToolDraft["state"]>("drafting");
  const [bState, setBState] = useState<ToolDraft["state"]>("drafting");
  const [position, setPosition] = useState<TranscriptPosition>();
  const [applied, setApplied] = useState<TranscriptWindow | null>(null);
  const drafts = useMemo(() => [draft("a", 0, aState), draft("b", 1, bState)], [aState, bState]);

  return (
    <>
      <button onClick={() => setAState("drafted")}>Mark A drafted</button>
      <button onClick={() => setAState("promoted")}>Promote A</button>
      <button onClick={() => setBState("discarded")}>Retract B</button>
      <main style={{ display: "grid", height: "520px", width: "720px" }}>
        <TranscriptViewport
          active
          client={client}
          sessionId="session"
          window={window}
          target={position?.target ?? tail}
          position={position}
          appliedWindow={applied}
          streamingEpoch="watch"
          drafts={drafts}
          validateViewport={() => true}
          onApplied={setApplied}
          onIncomplete={() => {}}
          onPositionChange={setPosition}
          onSeek={() => {}}
        />
      </main>
    </>
  );
}

render(<Fixture />, document.body);
