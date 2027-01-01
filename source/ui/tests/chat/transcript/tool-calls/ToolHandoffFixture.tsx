import { render } from "preact";
import { useMemo, useState } from "preact/hooks";
import { TranscriptViewport } from "../../../../src/chat/transcript/viewport/TranscriptViewport.tsx";
import { SessionClient } from "../../../../src/sessions/SessionClient.ts";
import type { ToolDraft } from "../../../../src/sessions/SessionEvents.ts";
import type {
  TranscriptRow,
  TranscriptWindow,
} from "../../../../src/sessions/transcript/TranscriptProtocol.ts";
import {
  promptBlock,
  promptRow,
  textRowAndBlock,
  transcriptWindow,
} from "../TranscriptFixtureData.ts";
import "../../../../src/base.css";

const client = new SessionClient(new URL(location.origin));
const question = location.search === "?question";
const command = location.search === "?command";
const name = question ? "ask_user" : command ? "bash" : "read";
const head = JSON.stringify(
  question
    ? { question: "Which route? ".repeat(50) }
    : command
      ? { command: "echo first\necho second\necho third" }
      : { path: "file.txt" },
);
const target = { kind: "tail" } as const;
const draft: ToolDraft = {
  session: "session",
  boot: "boot",
  version: 1,
  executionId: "execution",
  requestId: "request",
  callId: "call",
  entryId: "entry",
  name,
  order: 0,
  state: "drafting",
  argumentBytes: head.length,
  head,
  tail: "",
};
function row(entryId: string, order: number): TranscriptRow {
  return {
    entryOrder: order,
    entry: {
      entry: { executionId: "execution", entryId, kind: "tool", historyRevision: 1 },
      createdAt: null,
      text: null,
      tool: {
        requestId: entryId === "entry" ? "request" : "seed-request",
        callId: entryId === "entry" ? "call" : `${entryId}-call`,
        name,
        started: true,
        interrupted: false,
        background: false,
        batchedWithPrevious: false,
        batchedWithNext: false,
        outcome: question ? null : "completed",
        isClosed: !question,
        startedAt: null,
        endedAt: null,
      },
    },
    child: null,
    fold: null,
    managedImages: [],
    toolLabel: {
      icon: question ? "askUser" : command ? "terminal" : "read",
      title: entryId === "entry" ? "file.txt" : "another.txt",
      detail: null,
      path: "file.txt",
    },
  };
}
function snapshot(mode: string): TranscriptWindow {
  const rows =
    mode === "draft" || mode === "multi-draft"
      ? [promptRow]
      : mode === "moved"
        ? [promptRow, row("other", 1), row("entry", 2)]
        : mode === "multi-promoted"
          ? [promptRow, row("entry", 1), row("entry2", 2)]
          : [promptRow, row("entry", 1)];
  const blocks = [
    promptBlock,
    ...rows.slice(1).map((item) => ({
      id: item.entry.entry.entryId,
      contentStamp: "1",
      entryOrder: item.entryOrder,
      kind: "tool" as const,
    })),
  ];
  if (mode === "reply") {
    const { row, block } = textRowAndBlock(2, "Here is the result.", 1);
    return transcriptWindow([...rows, row], [...blocks, block], 3);
  }
  return transcriptWindow(rows, blocks, mode === "draft" ? 1 : 2);
}
function Fixture() {
  const [mode, setMode] = useState("draft");
  const drafts = mode.startsWith("multi")
    ? [{ ...draft, entryId: "entry2", callId: "call2", order: 1 }, draft]
    : [draft];
  const window = useMemo(() => snapshot(mode), [mode]);
  const [applied, setApplied] = useState<TranscriptWindow | null>(null);
  return (
    <>
      <button onClick={() => setMode("promoted")}>Promote</button>
      <button onClick={() => setMode("reply")}>Reply</button>
      <button onClick={() => setMode("moved")}>Move and promote</button>
      <button onClick={() => setMode("multi-draft")}>Prepare simultaneous</button>
      <button onClick={() => setMode("multi-promoted")}>Promote simultaneously</button>
      <button onClick={() => setMode("draft")}>Reset</button>
      <div style={{ display: "grid", height: "400px", width: "720px" }}>
        <TranscriptViewport
          active
          client={client}
          sessionId="session"
          window={window}
          target={target}
          position={undefined}
          appliedWindow={applied}
          streamingEpoch="watch"
          drafts={drafts}
          {...(question && {
            questions: { client, sessionId: "session", connected: true, notice: mode },
          })}
          validateViewport={() => true}
          onApplied={setApplied}
          onIncomplete={() => {}}
          onPositionChange={() => {}}
          onSeek={() => {}}
        />
      </div>
    </>
  );
}
render(<Fixture />, document.body);
