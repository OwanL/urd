import { render } from "preact";
import { useState } from "preact/hooks";
import { TranscriptViewport } from "../../chat/transcript/TranscriptViewport.tsx";
import { startMotionPreference } from "../../preferences/MotionPreference.ts";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import type {
  TranscriptBlock,
  TranscriptRow,
  TranscriptWindow,
} from "../../sessions/transcript/TranscriptProtocol.ts";
import "../../base.css";

const rows: TranscriptRow[] = [];
const blocks: TranscriptBlock[] = [];
for (let index = 0; index < 320; index++) {
  const id = `row-${index}`;
  const text = `Message ${index}: ${"A sentence for layout and scrolling. ".repeat(3)}`;
  const source = { start: 0, end: text.length };
  rows.push({
    entryOrder: index,
    entry: {
      entry: { executionId: "run", entryId: id, kind: "text", historyRevision: 1 },
      text: null,
      tool: null,
      createdAt: null,
    },
    toolLabel: null,
    child: null,
    fold: null,
    managedImages: [],
  });
  blocks.push({
    id,
    entryOrder: index,
    contentStamp: id,
    kind: "text",
    markdown: {
      id,
      representationVersion: 1,
      identity: { entryId: id, messageId: id, entryOrder: index },
      order: 0,
      kind: "markdown",
      source,
      contentStamp: id,
      geometry: { textUtf8Bytes: text.length, lineBreaks: 0 },
      contexts: [{ kind: "paragraph", sourceStart: 0 }],
      text: [{ context: 1, kind: "text", text, source }],
      values: [],
    },
  });
}
function history(count: number): TranscriptWindow {
  return {
    state: {
      sessionId: "fixture",
      historyRevision: count,
      positionVersion: count,
      entryCount: count,
      totalWeight: count * 256,
    },
    formatterVersion: 1,
    rows: rows.slice(0, count),
    blocks: blocks.slice(0, count),
    hasBefore: false,
    hasAfter: false,
    anchor: null,
    beforeCursor: null,
    afterCursor: null,
  };
}
const client = {} as SessionClient;
function Fixture() {
  const [count, setCount] = useState(300);
  const [applied, setApplied] = useState<TranscriptWindow | null>(null);
  const [current, setCurrent] = useState(() => history(300));
  return (
    <>
      <button
        onClick={() => {
          setCount(count + 1);
          setCurrent(history(count + 1));
        }}
      >
        Append
      </button>
      <main data-chat-session="fixture">
        <TranscriptViewport
          client={client}
          sessionId="fixture"
          window={current}
          appliedWindow={applied}
          active
          position={undefined}
          target={{ kind: "tail" }}
          onPositionChange={() => {}}
          onSeek={() => {}}
          onApplied={setApplied}
          onIncomplete={() => {}}
          validateViewport={() => true}
        />
      </main>
    </>
  );
}
document.head.insertAdjacentHTML(
  "beforeend",
  "<style>main { height: 500px; width: 700px; display: flex; flex-direction: column; }</style>",
);
startMotionPreference();
render(<Fixture />, document.body);
