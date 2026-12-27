import { render } from "preact";
import { BlockContent } from "../../../../src/chat/transcript/BlockContent.tsx";
import { TranscriptTail } from "../../../../src/chat/transcript/streaming/TranscriptTail.tsx";
import { tailDrafts } from "../../../../src/chat/transcript/streaming/TranscriptTailDrafts.ts";
import { TranscriptRows } from "../../../../src/chat/transcript/TranscriptRows.tsx";
import { transcriptItems } from "../../../../src/chat/transcript/viewport/TranscriptLayout.ts";
import { ViewportActivity } from "../../../../src/chat/transcript/viewport/ViewportActivity.ts";
import { ToolRowInteractionsProvider } from "../../../../src/chat/transcript/tool-calls/ToolRowInteractions.tsx";
import { ToolRow } from "../../../../src/chat/transcript/tool-calls/ToolRow.tsx";
import { SessionClient } from "../../../../src/sessions/SessionClient.ts";
import type { ToolDraft } from "../../../../src/sessions/SessionEvents.ts";
import type {
  TranscriptBlock,
  TranscriptRow,
  TranscriptWindow,
} from "../../../../src/sessions/transcript/TranscriptProtocol.ts";
import "../../../../src/base.css";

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
  name: entryId === "first" ? "write" : entryId === "second" ? "browser" : "read",
  order,
  state,
  argumentBytes: 2,
  head:
    entryId === "first"
      ? '{"path":"draft.txt","content":"Draft preview text"}'
      : entryId === "second"
        ? '{"action":"navigate","url":"https://example.com/path?private=value"}'
        : "{}",
  tail: "",
});
const drafts = [
  draft("second", "execution", "request", 2, "promoted"),
  draft("other", "y", "request", 0, "drafted"),
  draft("first", "execution", "request", 1, "drafting"),
  draft("entry", "execution", "request", 0, "promoted"),
];
const tail = tailDrafts(drafts, [row.entry]);
const subagentRows = (
  [
    ["first-child", "tool", "first-call"],
    ["second-child", "tool", "second-call"],
    ["first-result", "toolCompletion", "first-call"],
    ["orphan-result", "toolCompletion", "orphan-call"],
  ] as const
).map(([entryId, kind, callId], index): TranscriptRow => ({
  ...row,
  entryOrder: index,
  entry: {
    ...row.entry,
    entry: { ...row.entry.entry, entryId, kind },
    tool: { ...tool, name: "subagent", callId },
  },
  toolLabel: null,
}));
function projectedRows(rows: TranscriptRow[], drafts?: ToolDraft[]) {
  const projection: TranscriptWindow = {
    ...window,
    rows,
    blocks: rows.map((item) => ({
      id: item.entry.entry.entryId,
      contentStamp: "1",
      entryOrder: item.entryOrder,
      kind: item.entry.entry.kind as "tool" | "toolCompletion",
    })),
  };
  const items = transcriptItems(projection);
  return (
    <TranscriptRows
      window={projection}
      drafts={drafts}
      items={items}
      range={{ start: 0, end: items.length }}
      editTarget={undefined}
      client={client}
      sessionId="session"
      viewport={viewport}
      onToggleFold={undefined}
      pinnedWork={undefined}
      responseStatusContext={undefined}
    />
  );
}

function labelFallbacks() {
  const rows: TranscriptRow[] = [];
  const promoted: ToolDraft[] = [];
  function add(entryId: string, label: TranscriptRow["toolLabel"], overrides?: Partial<ToolDraft>) {
    const identity = {
      executionId: `execution-${entryId}`,
      requestId: `request-${entryId}`,
      callId: entryId,
    };
    rows.push({
      ...row,
      entryOrder: rows.length,
      entry: {
        ...row.entry,
        entry: { ...row.entry.entry, entryId, executionId: identity.executionId },
        tool: {
          ...tool,
          requestId: identity.requestId,
          callId: identity.callId,
          name: overrides ? "read" : "custom_tool",
          isClosed: false,
          outcome: null,
        },
      },
      toolLabel: label,
    });
    if (overrides) {
      const head = JSON.stringify({ path: `src/${entryId}.txt` });
      promoted.push({
        ...draft(entryId, identity.executionId, identity.requestId, promoted.length, "promoted"),
        head,
        argumentBytes: head.length,
        ...overrides,
      });
    }
  }
  add("missing-label", null);
  add("matched-draft", null, {});
  add("stored-label", row.toolLabel, {});
  add("empty-label", { icon: "read", title: "", detail: null, path: null }, {});
  add("request-mismatch", null, { requestId: "other" });
  add("execution-mismatch", null, { executionId: "other" });
  add("entry-mismatch", null, { entryId: "other" });
  add("call-mismatch", null, { callId: "other" });
  add("name-mismatch", null, { name: "write" });
  add("discarded", null, { state: "discarded" });
  return projectedRows(rows, promoted);
}

render(
  <ToolRowInteractionsProvider client={client} sessionId="session" historyRevision={7} root={null}>
    <BlockContent
      block={block}
      row={row}
      batchContinues={row.entry.entry.entryId === tail.continuesFrom}
      first
      last
      editable={false}
      client={client}
      sessionId="session"
      viewport={viewport}
    />
    <TranscriptTail window={window} pendingDrafts={tail.pending} viewport={viewport} />
    <ToolRow
      tool={{
        ...tool,
        name: "browser",
        callId: "browser-call",
        isClosed: false,
        outcome: null,
        startedAt: new Date(Date.now() - 14_000).toISOString(),
      }}
      label={{
        icon: "browser",
        title: "navigate to example.com",
        detail: "new tab with a long detail to exercise clipping at narrow widths",
        path: null,
      }}
      root={null}
      paused={false}
    />
    <ToolRow
      tool={{
        ...tool,
        name: "browser",
        callId: "failed-click",
        outcome: "failed",
        startedAt: "2026-01-01T00:00:00Z",
        endedAt: "2026-01-01T00:00:10Z",
      }}
      label={{ icon: "browser", title: "click", detail: null, path: null }}
      root={null}
      paused={false}
    />
    <ToolRow
      tool={{
        ...tool,
        name: "bash",
        callId: "background-call",
        background: true,
        isClosed: false,
        outcome: null,
        startedAt: new Date(Date.now() - 14_000).toISOString(),
      }}
      label={{ icon: "terminal", title: "npm run build", detail: null, path: null }}
      root={null}
      paused
    />
    <section aria-label="Subagent grouping">{projectedRows(subagentRows)}</section>
    {new URLSearchParams(location.search).has("labels") && labelFallbacks()}
  </ToolRowInteractionsProvider>,
  document.body,
);
