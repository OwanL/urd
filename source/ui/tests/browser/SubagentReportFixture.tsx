import { render } from "preact";
import { useState } from "preact/hooks";
import "../../base.css";
import { SubagentRow } from "../../chat/transcript/SubagentRow.tsx";
import { ViewportActivity } from "../../chat/transcript/ViewportActivity.ts";
import { ToolRowInteractionsProvider } from "../../chat/transcript/tool-calls/ToolRowInteractions.tsx";
import { SubagentNavigationContext } from "../../chat/subagents/SubagentNavigation.ts";
import { SessionClient } from "../../sessions/SessionClient.ts";
import type { TranscriptRow } from "../../sessions/transcript/TranscriptProtocol.ts";

const client = new SessionClient(new URL(location.href));
const viewport = new ViewportActivity();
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
      started: true,
      interrupted: false,
      background: true,
      batchedWithPrevious: false,
      batchedWithNext: false,
      outcome: "completed",
      isClosed: true,
      startedAt: null,
      endedAt: null,
    },
  },
  child: {
    sessionId: "child",
    title: "Reviewer",
    modelId: null,
    costUsd: null,
    costPartial: false,
  },
  toolLabel: null,
  fold: null,
  managedImages: [],
};

function Fixture() {
  const [root, setRoot] = useState<HTMLElement | null>(null);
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
        <SubagentNavigationContext.Provider value={() => {}}>
          <SubagentRow
            row={row}
            client={client}
            sessionId="parent"
            viewport={viewport}
            presentation={{ kind: "call", hasCompletion: false }}
          />
        </SubagentNavigationContext.Provider>
      </ToolRowInteractionsProvider>
    </div>
  );
}

render(<Fixture />, document.body);
