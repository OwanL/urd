import { render } from "preact";
import { useState } from "preact/hooks";
import { PendingTranscript } from "../../../../src/chat/transcript/PendingTranscript.tsx";
import { TranscriptViewport } from "../../../../src/chat/transcript/viewport/TranscriptViewport.tsx";
import { startMotionPreference } from "../../../../src/preferences/MotionPreference.ts";
import type { SessionClient } from "../../../../src/sessions/SessionClient.ts";
import type {
  TranscriptBlock,
  TranscriptRow,
  TranscriptWindow,
} from "../../../../src/sessions/transcript/TranscriptProtocol.ts";
import { snapshot } from "../../../support/fixtures/SessionSnapshots.ts";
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
const preview = "Could we stop for lunch?\nSomewhere quiet.";
const split = location.search === "?split";
const messageBlocks = (split ? preview.split("\n") : [preview]).map((text, order) => {
  const { block } = textRowAndBlock(300, text, 300);
  const id = `${block.id}-${order}`;
  return { ...block, id, kind: "markdown" as const, markdown: { ...block.markdown!, id, order } };
});
const pending = snapshot({
  sessionId: "fixture",
  historyRevision: 300,
  pendingInputs: [{ submissionId: "row-300", preview, isClaimed: true }],
});
const client = {
  getPendingUserMessagePresentation: async () => ({
    markdown: split ? messageBlocks.map((block) => block.markdown) : [],
    images: [],
    truncated: !split,
  }),
} as unknown as SessionClient;
function Fixture() {
  const [sending, setSending] = useState(false);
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
      <button onClick={() => setSending(true)}>Send</button>
      <button
        onClick={() => {
          const next = history(301);
          const { row } = textRowAndBlock(300, preview, 300);
          setCurrent({
            ...next,
            state: { ...next.state, historyRevision: 300 },
            rows: [
              ...next.rows.slice(0, -1),
              {
                ...row,
                entry: {
                  ...row.entry,
                  entry: { ...row.entry.entry, kind: "user" },
                  ...(!split && {
                    response: { modelId: "test", reasoningEffort: "", startedAt: null },
                  }),
                },
              },
            ],
            blocks: [...next.blocks.slice(0, -1), ...messageBlocks],
          });
        }}
      >
        Acknowledge
      </button>
      <main data-chat-session="fixture">
        <TranscriptViewport
          client={client}
          sessionId="fixture"
          responseStatusContext={{
            client,
            sessionId: "fixture",
            modelNames: new Map(),
            visible: true,
          }}
          window={current}
          appliedWindow={applied}
          streamingEpoch="fixture"
          renderPrepass={
            sending
              ? (entries, viewport) => (
                  <PendingTranscript
                    snapshot={pending}
                    entries={entries}
                    viewport={viewport}
                    context={{ client, sessionId: "fixture", modelNames: new Map(), visible: true }}
                  />
                )
              : undefined
          }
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
