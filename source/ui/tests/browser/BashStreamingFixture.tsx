import { render } from "preact";
import { startMotionPreference } from "../../preferences/MotionPreference.ts";
import { useEffect, useMemo, useRef, useState } from "preact/hooks";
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
const command = new URLSearchParams(location.search).has("long")
  ? `printf '${"abcdefghijklmnopqrstuvwxyz".repeat(10)}'\nprintf 'second line'`
  : "printf abcdefghijklmnopqrstuvwxyz";
const write = new URLSearchParams(location.search).has("write");
const writeContent = Array.from({ length: 8 }, (_, index) => `preview line ${index + 1}`).join(
  "\n",
);
const firstChunk = write
  ? '{"path":"file.txt","content":"preview line 1'
  : '{"command":"printf abcdefgh';
const fullArguments = JSON.stringify(
  write ? { path: "file.txt", content: writeContent } : { command },
);
type Stage =
  | "chunk1"
  | "chunk2"
  | "drafted"
  | "unlabeled"
  | "labeled"
  | "discarded"
  | "closed"
  | "closed-labeled"
  | "wrong-request"
  | "wrong-execution";
const draft: ToolDraft = {
  session: "session",
  boot: "boot",
  version: 1,
  executionId: "execution",
  requestId: "request",
  callId: "call",
  entryId: "entry",
  name: write ? "write" : "bash",
  order: 0,
  state: "drafting",
  argumentBytes: fullArguments.length,
  head: fullArguments,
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
        callId: "call",
        name: "bash",
        started: true,
        interrupted: false,
        background: false,
        batchedWithPrevious: false,
        batchedWithNext: false,
        outcome: null,
        isClosed: false,
        startedAt: null,
        endedAt: null,
      },
    },
    child: null,
    fold: null,
    managedImages: [],
    toolLabel: {
      icon: "terminal",
      title: entryId === "entry" ? "printf abcdefg…" : "another command",
      detail: null,
      path: null,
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
function snapshot(mode: Stage): TranscriptWindow {
  const baseEntry = row("entry", 1);
  const entry =
    mode === "closed" || mode === "closed-labeled"
      ? {
          ...baseEntry,
          entry: {
            ...baseEntry.entry,
            tool: { ...baseEntry.entry.tool!, isClosed: true, outcome: "completed" as const },
          },
          toolLabel:
            mode === "closed-labeled"
              ? { icon: "terminal" as const, title: "printf abcdefg…", detail: null, path: null }
              : baseEntry.toolLabel,
        }
      : baseEntry;
  const baseOther = row("other", 2);
  const other = {
    ...baseOther,
    toolLabel: null,
    entry: {
      ...baseOther.entry,
      entry: { ...baseOther.entry.entry, executionId: "other-execution" },
    },
  };
  const rows =
    mode === "chunk1" || mode === "chunk2" || mode === "drafted"
      ? [seed]
      : [
          seed,
          mode === "labeled" || mode === "closed-labeled" ? entry : { ...entry, toolLabel: null },
          other,
        ];
  return {
    state: {
      sessionId: "session",
      historyRevision: 1,
      positionVersion: mode === "labeled" ? 3 : mode === "unlabeled" ? 2 : 1,
      entryCount: rows.length,
      totalWeight: rows.length,
    },
    formatterVersion: 2,
    rows,
    blocks: [
      seedBlock,
      ...rows.slice(1).map((item) => ({
        id: item.entry.entry.entryId,
        contentStamp: mode === "labeled" && item.entry.entry.entryId === "entry" ? "2" : "1",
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
  const [mode, setMode] = useState<Stage>("chunk1");
  const timers = useRef<ReturnType<typeof setTimeout>[]>([]);
  function stopReplay() {
    for (const timer of timers.current) clearTimeout(timer);
    timers.current = [];
  }
  useEffect(() => stopReplay, []);
  function go(stage: Stage) {
    stopReplay();
    setMode(stage);
  }
  function replay() {
    stopReplay();
    setMode("chunk1");
    const stages: Stage[] = ["chunk2", "drafted", "unlabeled", "labeled"];
    timers.current = stages.map((stage, index) =>
      globalThis.setTimeout(() => setMode(stage), (index + 1) * 1300),
    );
  }
  const drafts = useMemo<ToolDraft[]>(() => {
    if (mode === "closed-labeled") return [];
    const head = mode === "chunk1" ? firstChunk : fullArguments;
    return [
      {
        ...draft,
        requestId: mode === "wrong-request" ? "other-request" : draft.requestId,
        executionId: mode === "wrong-execution" ? "other-execution" : draft.executionId,
        version: mode === "chunk1" ? 1 : 2,
        head,
        argumentBytes: head.length,
        state:
          mode === "drafted"
            ? "drafted"
            : mode === "discarded"
              ? "discarded"
              : mode === "unlabeled" ||
                  mode === "labeled" ||
                  mode === "closed" ||
                  mode === "wrong-request" ||
                  mode === "wrong-execution"
                ? "promoted"
                : "drafting",
      },
    ];
  }, [mode]);
  const window = useMemo(() => snapshot(mode), [mode]);
  const [applied, setApplied] = useState<{
    window: TranscriptWindow;
    drafts: readonly ToolDraft[];
  } | null>(null);
  return (
    <>
      <button onClick={() => go("chunk1")}>Chunk 1</button>
      <button onClick={() => go("chunk2")}>Chunk 2</button>
      <button onClick={() => go("drafted")}>Finish arguments</button>
      <button onClick={() => go("unlabeled")}>Promote without label</button>
      <button onClick={() => go("labeled")}>Supply final label</button>
      <button onClick={replay}>Replay</button>
      <button onClick={() => go("discarded")}>Discard draft</button>
      <button onClick={() => go("closed")}>Close tool</button>
      <button onClick={() => go("closed-labeled")}>Close with label</button>
      <button onClick={() => go("wrong-request")}>Mismatched request</button>
      <button onClick={() => go("wrong-execution")}>Mismatched execution</button>
      <div
        data-fixture-stage={mode}
        data-fixture-applied-draft={applied?.drafts[0]?.state ?? "none"}
        data-fixture-applied-label={String(
          Boolean(
            applied?.window.rows.find((item) => item.entry.entry.entryId === "entry")?.toolLabel,
          ),
        )}
        style={{ display: "grid", height: "400px", width: "720px" }}
      >
        <TranscriptViewport
          active
          client={client}
          sessionId="session"
          window={window}
          target={target}
          position={undefined}
          appliedWindow={applied?.window ?? null}
          streamingEpoch="watch"
          drafts={applied?.drafts}
          stagedDrafts={drafts}
          validateViewport={() => true}
          onApplied={(next) => setApplied({ window: next, drafts })}
          onIncomplete={() => {}}
          onPositionChange={() => {}}
          onSeek={() => {}}
        />
      </div>
    </>
  );
}
startMotionPreference();
render(<Fixture />, document.body);
