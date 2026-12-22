import { render } from "preact";
import { useState } from "preact/hooks";
import { TranscriptRows } from "../../../src/chat/transcript/TranscriptRows.tsx";
import { transcriptItems } from "../../../src/chat/transcript/viewport/TranscriptLayout.ts";
import { ViewportActivity } from "../../../src/chat/transcript/viewport/ViewportActivity.ts";
import { SessionClient } from "../../../src/sessions/SessionClient.ts";
import type {
  TranscriptRow,
  TranscriptWindow,
} from "../../../src/sessions/transcript/TranscriptProtocol.ts";
import "../../../src/base.css";

const client = new SessionClient(new URL(location.href));
const viewport = new ViewportActivity();
viewport.setRoot(document.body);
const summary = {
  boundaryId: "initial",
  category: "context",
  state: "completed",
  candidateCount: 1,
  resultCount: 1,
};
const compactionSummary = { ...summary, boundaryId: "compaction", category: "resources" };
const row = (entryOrder: number, kind: "user" | "tool" | "compaction"): TranscriptRow => ({
  entryOrder,
  entry: {
    entry: { executionId: "execution", entryId: `${kind}-${entryOrder}`, kind, historyRevision: 1 },
    createdAt: null,
    text: null,
    tool: null,
    ...(kind === "user"
      ? {
          response: { modelId: "model", reasoningEffort: "high", startedAt: null },
          preparation: [summary],
        }
      : {}),
    ...(kind === "compaction" ? { preparation: [compactionSummary] } : {}),
  },
  preparationInWork: kind === "user" ? ["context"] : kind === "compaction" ? ["resources"] : [],
  fold:
    kind === "tool"
      ? {
          firstOrder: 1,
          answerOrder: 3,
          workingMs: 1000,
          preparation: [summary, compactionSummary],
        }
      : null,
  child: null,
  toolLabel: null,
  managedImages: [],
});
const rows = [row(0, "user"), row(1, "tool"), row(2, "compaction")];
const blocks = [
  { id: "user", contentStamp: "user", entryOrder: 0, kind: "user" as const },
  { id: "work", contentStamp: "work", entryOrder: 1, kind: "workedFor" as const },
  { id: "compaction", contentStamp: "compaction", entryOrder: 2, kind: "compaction" as const },
];
function Fixture() {
  const [open, setOpen] = useState(false);
  const mode = new URL(location.href).searchParams.get("mode");
  const selected =
    mode === "boundary" || mode === "fallback" ? [0, 2] : mode === "fold" ? [1] : [0, 1, 2];
  const window: TranscriptWindow = {
    state: {
      sessionId: "session",
      historyRevision: 1,
      positionVersion: 1,
      entryCount: 3,
      totalWeight: 3,
    },
    formatterVersion: 2,
    blocks: selected.map((index) => blocks[index]!),
    rows: selected.map((index) =>
      mode === "fallback" ? { ...rows[index]!, preparationInWork: null } : rows[index]!,
    ),
    hasBefore: false,
    hasAfter: false,
    anchor: null,
    beforeCursor: null,
    afterCursor: null,
    openWork: new Set(open ? ["execution"] : []),
  };
  const items = transcriptItems(window);
  return (
    <TranscriptRows
      window={window}
      items={items}
      range={{ start: 0, end: items.length }}
      editTarget={undefined}
      client={client}
      sessionId="session"
      viewport={viewport}
      onToggleFold={() => setOpen(!open)}
      pinnedWork={undefined}
      responseStatusContext={{ client, sessionId: "session", modelNames: new Map(), visible: true }}
    />
  );
}
render(<Fixture />, document.body);
