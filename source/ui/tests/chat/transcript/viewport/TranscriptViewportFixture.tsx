import { render } from "preact";
import { useState } from "preact/hooks";
import { TranscriptViewport } from "../../../../src/chat/transcript/viewport/TranscriptViewport.tsx";
import { startMotionPreference } from "../../../../src/preferences/MotionPreference.ts";
import type { SessionClient } from "../../../../src/sessions/SessionClient.ts";
import type {
  TranscriptBlock,
  TranscriptRow,
  TranscriptWindow,
} from "../../../../src/sessions/transcript/TranscriptProtocol.ts";
import { textRowAndBlock, textWindow } from "../TranscriptFixtureData.ts";
import "../../../../src/base.css";

const rows: TranscriptRow[] = [];
const blocks: TranscriptBlock[] = [];
for (let index = 0; index < 320; index++) {
  const { row, block } = textRowAndBlock(
    index,
    `Message ${index}: ${"A sentence for layout and scrolling. ".repeat(3)}`,
    1,
  );
  rows.push(row);
  blocks.push(block);
}
function history(count: number): TranscriptWindow {
  return textWindow(count, rows.slice(0, count), blocks.slice(0, count));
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
          onSeek={(target) => {
            // The latest row may be outside the mounted range after a resize.
            if (target.kind === "tail") setCurrent(history(count));
          }}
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
