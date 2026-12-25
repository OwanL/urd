import { render } from "preact";
import { useState } from "preact/hooks";
import { TranscriptViewport } from "../../../../src/chat/transcript/viewport/TranscriptViewport.tsx";
import { SessionClient } from "../../../../src/sessions/SessionClient.ts";
import { followLatest } from "../../../../src/sessions/transcript/TranscriptPosition.ts";
import type { TranscriptWindow } from "../../../../src/sessions/transcript/TranscriptProtocol.ts";
import { textRowAndBlock, transcriptWindow } from "../TranscriptFixtureData.ts";

const client = new SessionClient(new URL(window.location.origin));
const key = "a".repeat(64);
const history = Array.from({ length: 100 }, (_, index) => {
  const { row, block } = textRowAndBlock(index, `Message ${index}`, 1);
  if (index !== 82) return { row, block };
  const markdown = block.markdown!;
  const source = markdown.source;
  return {
    row: { ...row, managedImages: [{ key, byteLength: 68, width: 1, height: 1 }] },
    block: {
      ...block,
      markdown: {
        ...markdown,
        contexts: [
          ...markdown.contexts,
          { kind: "image" as const, parent: 1, sourceStart: 0, textStart: 1 },
        ],
        text: [{ context: 2, kind: "text" as const, text: "Screenshot", source }],
        values: [{ context: 2, kind: "imageKey" as const, text: key, source }],
      },
    },
  };
});

function page(start: number, end: number, version: number): TranscriptWindow {
  const slice = history.slice(start, end);
  return {
    ...transcriptWindow(
      slice.map(({ row }) => row),
      slice.map(({ block }) => block),
      version,
    ),
    hasBefore: start > 0,
    hasAfter: end < history.length,
  };
}

const latest = page(10, 100, 1);
const anchored = page(10, 100, 2);
const older = page(5, 95, 3);
const returned = page(10, 100, 4);

function Fixture() {
  const [current, setCurrent] = useState(latest);
  const [applied, setApplied] = useState<TranscriptWindow | null>(null);
  const [position, setPosition] = useState(followLatest);
  return (
    <main style={{ height: "600px", display: "flex", flexDirection: "column" }}>
      <div>
        <button onClick={() => setCurrent(anchored)}>Anchor</button>
        <button onClick={() => setCurrent(older)}>Older</button>
        <button onClick={() => setCurrent(returned)}>Latest</button>
      </div>
      <TranscriptViewport
        active
        client={client}
        sessionId="session"
        window={current}
        appliedWindow={applied}
        target={current === anchored || current === older ? position.target : { kind: "tail" }}
        position={position}
        loadingAdjacent={current === older && current !== applied ? "before" : null}
        seekingLatest={current === returned && current !== applied}
        onPositionChange={setPosition}
        onSeek={() => {}}
        onApplied={setApplied}
        onIncomplete={() => {}}
        validateViewport={() => true}
      />
    </main>
  );
}

document.head.insertAdjacentHTML(
  "beforeend",
  "<style>.transcript-block { height: 24px; overflow: hidden; } .transcript-markdown p { margin: 0; }</style>",
);
render(<Fixture />, document.body);
