import { ToolRowInteractionsProvider } from "../../chat/transcript/tool-calls/ToolRowInteractions.tsx";
import { render } from "preact";
import { useState } from "preact/hooks";
import "../../base.css";
import { SubagentNavigationContext } from "../../chat/subagents/SubagentNavigation.ts";
import { SubagentRow } from "../../chat/transcript/SubagentRow.tsx";
import { ViewportActivity } from "../../chat/transcript/ViewportActivity.ts";
import { SessionClient } from "../../sessions/SessionClient.ts";
import type { TranscriptRow } from "../../sessions/transcript/TranscriptProtocol.ts";

const client = new SessionClient(new URL(location.href));
const viewport = new ViewportActivity();
const params = new URLSearchParams(location.search);
const failed = params.has("failed");
const completed = params.has("completed");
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
      outcome: failed ? "failed" : completed ? "completed" : null,
      isClosed: failed || completed,
      startedAt: null,
      endedAt: null,
    },
  },
  child: params.has("projected")
    ? {
        sessionId: "child",
        title: "Projected child",
        modelId: "fixture-model",
        costUsd: 0.3,
        costPartial: false,
      }
    : null,
  toolLabel: null,
  fold: null,
  managedImages: [],
};

function Fixture() {
  const [root, setRoot] = useState<HTMLElement | null>(null);
  const [opened, setOpened] = useState("");
  const [settled, setSettled] = useState(failed || completed);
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
          <SubagentRow
            row={currentRow}
            client={client}
            sessionId="parent"
            viewport={viewport}
            presentation={{ kind: "call", heading: "Subagent", hasCompletion: settled }}
            modelNames={new Map([["fixture-model", "Claude Sonnet 4.6"]])}
          />
        </SubagentNavigationContext.Provider>
      </ToolRowInteractionsProvider>
      {opened && <output>{opened}</output>}
      <button onClick={() => setSettled(true)}>Complete fixture</button>
    </div>
  );
}

render(<Fixture />, document.body);
