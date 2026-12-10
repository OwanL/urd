import { render } from "preact";
import { useMemo, useState } from "preact/hooks";
import { TranscriptViewport } from "../../chat/transcript/TranscriptViewport.tsx";
import { SessionClient } from "../../sessions/SessionClient.ts";
import type { ToolDraft } from "../../sessions/SessionEvents.ts";
import type {
  TranscriptRow,
  TranscriptWindow,
} from "../../sessions/transcript/TranscriptProtocol.ts";
import "../../base.css";

const client = new SessionClient(new URL(location.origin));
const target = { kind: "tail" } as const;
const draft: ToolDraft = {
  session: "session",
  boot: "boot",
  version: 1,
  executionId: "execution",
  requestId: "request",
  callId: "call",
  entryId: "entry",
  name: "read",
  order: 0,
  state: "drafting",
  argumentBytes: 19,
  head: '{"path":"file.txt"}',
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
        name: "read",
        started: true,
        interrupted: false,
        background: false,
        batchedWithPrevious: false,
        batchedWithNext: false,
        outcome: "completed",
        isClosed: true,
        startedAt: null,
        endedAt: null,
      },
    },
    child: null,
    fold: null,
    managedImages: [],
    toolLabel: {
      icon: "read",
      title: entryId === "entry" ? "file.txt" : "another.txt",
      detail: null,
      path: "file.txt",
    },
  };
}
const seed: TranscriptRow = {
  entryOrder: 0,
  entry: {
    entry: { executionId: "execution", entryId: "seed", kind: "user", historyRevision: 1 },
    createdAt: null,
    text: null,
    tool: null,
  },
  child: null,
  fold: null,
  managedImages: [],
  toolLabel: null,
};
const prompt = "Please read file.txt";
const source = { start: 0, end: prompt.length };
const seedBlock = {
  id: "seed",
  contentStamp: "1",
  entryOrder: 0,
  kind: "markdown" as const,
  markdown: {
    id: "seed",
    representationVersion: 1,
    identity: { entryId: "seed", messageId: "seed", entryOrder: 0 },
    order: 0,
    kind: "markdown" as const,
    source,
    contentStamp: "1",
    geometry: { textUtf8Bytes: prompt.length, lineBreaks: 0 },
    contexts: [{ kind: "paragraph" as const, sourceStart: 0 }],
    text: [{ context: 1, kind: "text" as const, text: prompt, source }],
    values: [],
  },
};
function snapshot(mode: string): TranscriptWindow {
  const rows =
    mode === "draft" || mode === "multi-draft"
      ? [seed]
      : mode === "moved"
        ? [seed, row("other", 1), row("entry", 2)]
        : mode === "multi-promoted"
          ? [seed, row("entry", 1), row("entry2", 2)]
          : [seed, row("entry", 1)];
  return {
    state: {
      sessionId: "session",
      historyRevision: 1,
      positionVersion: mode === "draft" ? 1 : 2,
      entryCount: rows.length,
      totalWeight: rows.length,
    },
    formatterVersion: 2,
    rows,
    blocks: [
      seedBlock,
      ...rows.slice(1).map((item) => ({
        id: item.entry.entry.entryId,
        contentStamp: "1",
        entryOrder: item.entryOrder,
        kind: "tool" as const,
      })),
    ],
    hasBefore: false,
    hasAfter: false,
    anchor: null,
    beforeCursor: null,
    afterCursor: null,
  };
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
