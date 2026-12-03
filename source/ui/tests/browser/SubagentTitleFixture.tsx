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
const failed = new URLSearchParams(location.search).has("failed");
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
      background: false,
      batchedWithPrevious: false,
      batchedWithNext: false,
      outcome: failed ? "failed" : null,
      isClosed: failed,
      startedAt: null,
      endedAt: null,
    },
  },
  child: null,
  toolLabel: null,
  fold: null,
  managedImages: [],
};

function Fixture() {
  const [opened, setOpened] = useState("");
  return (
    <div ref={(node) => viewport.setRoot(node)} style={{ height: 120, overflow: "auto" }}>
      <SubagentNavigationContext.Provider value={(child) => setOpened(child.id)}>
        <SubagentRow
          row={row}
          client={client}
          sessionId="parent"
          viewport={viewport}
          presentation={{ kind: "call", heading: "Subagent", hasCompletion: false }}
          modelNames={new Map([["fixture-model", "Claude Sonnet 4.6"]])}
        />
      </SubagentNavigationContext.Provider>
      {opened && <output>{opened}</output>}
    </div>
  );
}

render(<Fixture />, document.body);
