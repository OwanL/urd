import { render } from "preact";
import { useState } from "preact/hooks";
import { PendingTranscript } from "../../../../src/chat/transcript/PendingTranscript.tsx";
import { TranscriptViewport } from "../../../../src/chat/transcript/viewport/TranscriptViewport.tsx";
import { startMotionPreference } from "../../../../src/preferences/MotionPreference.ts";
import type { ToolDraft } from "../../../../src/sessions/SessionEvents.ts";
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
const params = new URLSearchParams(location.search);
const split = params.has("split");
const images = params.has("images")
  ? ["one", "two"].map((imageId) => ({ imageId, width: 120, height: 80 }))
  : [];
const messageBlocks = (split ? preview.split("\n") : [preview]).map((text, order) => {
  const { block } = textRowAndBlock(300, text, 300);
  const id = `${block.id}-${order}`;
  const markdown = { ...block.markdown!, id, order };
  // A tall list can fill the first mounted slice without its introductory paragraph.
  if (order && params.has("tall")) markdown.text = Array(150).fill(markdown.text[0]);
  return { ...block, id, kind: "markdown" as const, markdown };
});
const pending = snapshot({
  sessionId: "fixture",
  historyRevision: 300,
  pendingInputs: [{ submissionId: "row-300", preview, isClaimed: true }],
});
const client = {
  getPendingUserMessagePresentation: async () => ({
    markdown: split ? messageBlocks.map((block) => block.markdown) : [],
    images,
    truncated: !split,
  }),
} as unknown as SessionClient;
function Fixture() {
  const [sending, setSending] = useState(false);
  const [question, setQuestion] = useState<ToolDraft>();
  const [count, setCount] = useState(300);
  const [applied, setApplied] = useState<TranscriptWindow | null>(null);
  const [current, setCurrent] = useState(() => history(params.has("work") ? 4 : 300));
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
      {params.has("work") && (
        <button
          onClick={() => {
            const fold = { firstOrder: 1, answerOrder: 3, workingMs: 1700 };
            setCurrent({
              ...current,
              rows: [rows[0]!, { ...rows[1]!, fold }, { ...rows[3]!, fold }],
              blocks: [
                blocks[0]!,
                { id: "work", entryOrder: 1, contentStamp: "work", kind: "workedFor" },
                blocks[3]!,
              ],
            });
          }}
        >
          Complete
        </button>
      )}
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
                  images,
                  ...((!split || params.has("header")) && {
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
      <button
        onClick={() =>
          setQuestion({
            session: "fixture",
            boot: "boot",
            version: 1,
            executionId: "run",
            requestId: "request",
            callId: "question",
            entryId: "question",
            name: "ask_user",
            order: 0,
            state: "drafting",
            argumentBytes: 2,
            head: "{}",
            tail: "",
          })
        }
      >
        Question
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
          drafts={question && [question]}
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
          onToggleFold={() => {}}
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
