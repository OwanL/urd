import { render } from "preact";
import { CompactionMarker } from "../../../src/chat/transcript/CompactionMarker.tsx";
import type { SessionClient } from "../../../src/sessions/SessionClient.ts";

let summaryReads = 0;
const client = {
  getCompactionSummary: async () => ({
    id: ++summaryReads === 2 ? "compact-entry" : "wrong-entry",
    summary: "Earlier discussion established the required behavior.",
    createdAt: "2026-12-04T00:00:00Z",
  }),
} as unknown as SessionClient;

render(
  <CompactionMarker
    client={client}
    sessionId="fixture"
    entry={{
      executionId: "execution",
      entryId: "compact-entry",
      kind: "compaction",
      historyRevision: 7,
    }}
    compaction={{
      reason: "manual",
      estimatedContextTokensBefore: 20_000,
      estimatedContextTokensAfter: 5_000,
    }}
  />,
  document.body,
);
