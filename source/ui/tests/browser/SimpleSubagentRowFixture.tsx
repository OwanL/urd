import { render } from "preact";
import { SubagentRow } from "../../chat/transcript-viewport/SubagentRow.tsx";
import { ViewportActivity } from "../../chat/transcript-viewport/ViewportActivity.ts";
import { SubagentNavigationContext } from "../../chat/subagents/SubagentNavigation.ts";
import { SessionClient } from "../../sessions/SessionClient.ts";
import type { TranscriptRow } from "../../sessions/transcript/TranscriptProtocol.ts";
import "../../base.css";

const viewport = new ViewportActivity();
const client = new SessionClient(new URL(location.href));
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
      outcome: null,
      isClosed: false,
      startedAt: null,
      endedAt: null,
    },
  },
  child: {
    sessionId: "child",
    title: "Projected title",
    modelId: "fixture-model",
    costUsd: 0.3,
    costPartial: false,
  },
  toolLabel: null,
  fold: null,
  managedImages: [],
};
render(
  <div ref={(node) => viewport.setRoot(node)} style={{ height: 120, overflow: "auto" }}>
    <SubagentNavigationContext.Provider value={() => {}}>
      <SubagentRow
        row={row}
        client={client}
        sessionId="parent"
        viewport={viewport}
        presentation={{ kind: "call", heading: "Subagent", hasCompletion: false }}
      />
    </SubagentNavigationContext.Provider>
  </div>,
  document.body,
);
