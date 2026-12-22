import { render } from "preact";
import { useMemo, useState } from "preact/hooks";
import { TranscriptViewport } from "../../../../../src/chat/transcript/viewport/TranscriptViewport.tsx";
import { SessionClient } from "../../../../../src/sessions/SessionClient.ts";
import type {
  TranscriptPosition,
  TranscriptRow,
  TranscriptWindow,
} from "../../../../../src/sessions/transcript/TranscriptProtocol.ts";
import "../../../../../src/base.css";

const client = new SessionClient(new URL(location.origin));
const tail = { kind: "tail" } as const;
const background = location.search === "?background";
const askOrder = 12;

function row(entryOrder: number, published: boolean): TranscriptRow {
  const completion = background && entryOrder === 29;
  const ask = entryOrder === askOrder || completion;
  const working = entryOrder === (published ? (background ? 30 : 29) : 28);
  const settled = ask ? !background || published : !working;
  return {
    entryOrder,
    entry: {
      entry: {
        executionId: "run",
        entryId: `row-${entryOrder}`,
        kind: completion ? "toolCompletion" : "tool",
        historyRevision: 1,
      },
      createdAt: null,
      text: null,
      tool: {
        requestId: `request-${ask ? askOrder : entryOrder}`,
        callId: `call-${ask ? askOrder : entryOrder}`,
        name: ask ? "ask_agent" : "read",
        started: true,
        interrupted: false,
        background: ask && background,
        batchedWithPrevious: false,
        batchedWithNext: false,
        outcome: settled ? "completed" : null,
        isClosed: settled,
        startedAt: null,
        endedAt: null,
      },
    },
    child: null,
    fold: null,
    toolLabel: ask
      ? { icon: "askAgent", title: "Reviewer", detail: "The question excerpt…", path: null }
      : { icon: "read", title: `Work item ${entryOrder}`, detail: null, path: null },
    managedImages: [],
  };
}

function transcript(published: boolean): TranscriptWindow {
  const count = published ? (background ? 31 : 30) : 29;
  const rows = Array.from({ length: count }, (_, index) => row(index, published));
  return {
    state: {
      sessionId: "session",
      historyRevision: 1,
      positionVersion: published ? 2 : 1,
      entryCount: rows.length,
      totalWeight: rows.length,
    },
    formatterVersion: 10,
    rows,
    blocks: rows.map(({ entryOrder, entry }) => ({
      id: `row-${entryOrder}`,
      entryOrder,
      kind: entry.entry.kind === "toolCompletion" ? "toolCompletion" : "tool",
      contentStamp: "1",
    })),
    hasBefore: false,
    hasAfter: false,
    beforeCursor: null,
    afterCursor: null,
    anchor: null,
  };
}

function Fixture() {
  const [published, setPublished] = useState(false);
  const window = useMemo(() => transcript(published), [published]);
  const [applied, setApplied] = useState<TranscriptWindow | null>(null);
  const [position, setPosition] = useState<TranscriptPosition>();
  return (
    <>
      <button onClick={() => setPublished(true)}>Publish newer work</button>
      <div style={{ display: "grid", height: "260px" }}>
        <TranscriptViewport
          active
          client={client}
          sessionId="session"
          window={window}
          target={position?.target ?? tail}
          position={position}
          appliedWindow={applied}
          streamingEpoch="watch"
          validateViewport={() => true}
          onApplied={setApplied}
          onIncomplete={() => {}}
          onPositionChange={setPosition}
          onSeek={() => {}}
        />
      </div>
    </>
  );
}

render(<Fixture />, document.body);
