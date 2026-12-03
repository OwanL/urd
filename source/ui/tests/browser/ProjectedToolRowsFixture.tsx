import { render } from "preact";
import { BlockContent } from "../../chat/transcript-viewport/BlockContent.tsx";
import { TranscriptTail } from "../../chat/transcript-viewport/TranscriptTail.tsx";
import { TranscriptRows } from "../../chat/transcript-viewport/TranscriptRows.tsx";
import { transcriptItems } from "../../chat/transcript-viewport/TranscriptLayout.ts";
import { ViewportActivity } from "../../chat/transcript-viewport/ViewportActivity.ts";
import { ToolRowInteractionsProvider } from "../../chat/transcript/tool-calls/ToolRowInteractions.tsx";
import { SessionClient } from "../../sessions/SessionClient.ts";
import type { ToolDraft } from "../../sessions/SessionEvents.ts";
import type {
  TranscriptBlock,
  TranscriptRow,
  TranscriptWindow,
} from "../../sessions/transcript/TranscriptProtocol.ts";
import "../../base.css";

const client = new SessionClient(new URL(location.href));
const viewport = new ViewportActivity();
const tool = {
  requestId: "request",
  callId: "call",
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
} as const;
const row: TranscriptRow = {
  entryOrder: 1,
  entry: {
    entry: { executionId: "execution", entryId: "entry", kind: "tool", historyRevision: 7 },
    createdAt: null,
    tool,
    text: null,
  },
  child: null,
  toolLabel: { icon: "read", title: "file.txt", detail: null, path: "file.txt" },
  fold: null,
  managedImages: [],
};
const block: TranscriptBlock = { id: "block", contentStamp: "block", entryOrder: 1, kind: "tool" };
const window: TranscriptWindow = {
  state: {
    sessionId: "session",
    historyRevision: 7,
    positionVersion: 1,
    entryCount: 1,
    totalWeight: 1,
  },
  formatterVersion: 2,
  blocks: [block],
  rows: [row],
  hasBefore: false,
  hasAfter: false,
  anchor: null,
  beforeCursor: null,
  afterCursor: null,
};
const draft = (
  entryId: string,
  executionId: string,
  requestId: string,
  order: number,
  state: ToolDraft["state"],
): ToolDraft => ({
  session: "session",
  boot: "boot",
  version: 1,
  executionId,
  requestId,
  callId: entryId,
  entryId,
  name: entryId === "first" ? "write" : "read",
  order,
  state,
  argumentBytes: 2,
  head: entryId === "first" ? '{"path":"draft.txt","content":"Draft preview text"}' : "{}",
  tail: "",
});
const drafts = [
  draft("second", "x", "batch", 2, "promoted"),
  draft("other", "y", "batch", 0, "drafted"),
  draft("first", "x", "batch", 1, "drafting"),
  draft("entry", "x", "batch", 0, "promoted"),
];
const subagentRows: TranscriptRow[] = [
  ["first-child", "tool", "first-call"],
  ["second-child", "tool", "second-call"],
  ["first-result", "toolCompletion", "first-call"],
  ["orphan-result", "toolCompletion", "orphan-call"],
].map(([entryId, kind, callId], index) => ({
  ...row,
  entryOrder: index,
  entry: {
    ...row.entry,
    entry: { ...row.entry.entry, entryId: entryId!, kind: kind as "tool" | "toolCompletion" },
    tool: { ...tool, name: "subagent", callId: callId! },
  },
  toolLabel: null,
}));
const subagentWindow: TranscriptWindow = {
  ...window,
  rows: subagentRows,
  blocks: subagentRows.map((item) => ({
    id: item.entry.entry.entryId,
    contentStamp: "1",
    entryOrder: item.entryOrder,
    kind: item.entry.entry.kind as "tool" | "toolCompletion",
  })),
};
const subagentItems = transcriptItems(subagentWindow);
render(
  <ToolRowInteractionsProvider client={client} sessionId="session" historyRevision={7} root={null}>
    <BlockContent
      block={block}
      row={row}
      first
      last
      editable={false}
      client={client}
      sessionId="session"
      viewport={viewport}
    />
    <TranscriptTail window={window} drafts={drafts} />
    <section aria-label="Subagent grouping">
      <TranscriptRows
        window={subagentWindow}
        items={subagentItems}
        range={{ start: 0, end: subagentItems.length }}
        editTarget={undefined}
        client={client}
        sessionId="session"
        viewport={viewport}
        onToggleFold={undefined}
        pinnedWork={undefined}
        responseStatusContext={undefined}
      />
    </section>
  </ToolRowInteractionsProvider>,
  document.body,
);
