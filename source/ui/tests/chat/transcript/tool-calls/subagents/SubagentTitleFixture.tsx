import { ToolRowInteractionsProvider } from "../../../../../src/chat/transcript/tool-calls/ToolRowInteractions.tsx";
import { render } from "preact";
import { useState } from "preact/hooks";
import "../../../../../src/base.css";
import { SubagentNavigationContext } from "../../../../../src/chat/subagents/SubagentNavigation.ts";
import { SubagentRow } from "../../../../../src/chat/transcript/tool-calls/subagents/SubagentRow.tsx";
import {
  LiveExecutionContext,
  ViewportActivity,
} from "../../../../../src/chat/transcript/viewport/ViewportActivity.ts";
import { SessionClient } from "../../../../../src/sessions/SessionClient.ts";
import type { TranscriptRow } from "../../../../../src/sessions/transcript/TranscriptProtocol.ts";

const client = new SessionClient(new URL(location.href));
const viewport = new ViewportActivity();
const params = new URLSearchParams(location.search);
const failed = params.has("failed");
const projected = params.has("projected");
const child = {
  sessionId: "child",
  title: projected ? "Projected child" : null,
  modelId: "fixture-model",
  costUsd: projected ? 0.3 : null,
  costPartial: false,
};
const row: TranscriptRow = {
  entryOrder: 1,
  entry: {
    entry: { executionId: "execution", entryId: "entry", kind: "tool", historyRevision: 0 },
    createdAt: null,
    text: null,
    tool: {
      requestId: "request",
      callId: "call",
      name: "subagent",
      started: !params.has("pending"),
      interrupted: false,
      background: params.has("background"),
      batchedWithPrevious: false,
      batchedWithNext: false,
      outcome: failed ? "failed" : null,
      isClosed: failed,
      startedAt: null,
      endedAt: null,
    },
  },
  child: failed || params.has("pending") || params.has("starting") ? null : child,
  toolLabel: null,
  fold: null,
  managedImages: [],
};

function Fixture() {
  const [root, setRoot] = useState<HTMLElement | null>(null);
  const [opened, setOpened] = useState("");
  const [settled, setSettled] = useState(failed);
  const [linkedChild, setLinkedChild] = useState(row.child);
  const currentRow = settled
    ? {
        ...row,
        entry: {
          ...row.entry,
          tool: {
            ...row.entry.tool!,
            isClosed: true,
            outcome: failed ? ("failed" as const) : ("completed" as const),
          },
        },
      }
    : row;
  return (
    <div
      ref={(node) => {
        viewport.setRoot(node);
        setRoot(node);
      }}
      style={{ height: 240, overflow: "auto" }}
    >
      <ToolRowInteractionsProvider
        client={client}
        sessionId="parent"
        historyRevision={0}
        root={root}
      >
        <SubagentNavigationContext.Provider value={(child) => setOpened(child.id)}>
          <LiveExecutionContext.Provider value={settled ? null : "execution"}>
            <SubagentRow
              row={{ ...currentRow, child: linkedChild }}
              client={client}
              sessionId="parent"
              viewport={viewport}
              presentation={{ kind: "call", hasCompletion: settled }}
              modelNames={new Map([["fixture-model", "Claude Sonnet 4.6"]])}
            />
          </LiveExecutionContext.Provider>
        </SubagentNavigationContext.Provider>
      </ToolRowInteractionsProvider>
      {opened && <output>{opened}</output>}
      {params.has("starting") && (
        <button onClick={() => setLinkedChild(child)}>Create child</button>
      )}
      <button onClick={() => setSettled(true)}>Complete fixture</button>
      <div style={{ marginTop: 500 }}>End of transcript</div>
    </div>
  );
}

render(<Fixture />, document.body);
