import { render } from "preact";
import { useState } from "preact/hooks";
import { PendingInputBubble } from "../../../src/chat/prompt-queue/PendingInputBubble.tsx";
import { backgroundWaitLabel } from "../../../src/chat/activity/RunActivity.ts";
import { TranscriptViewport } from "../../../src/chat/transcript/viewport/TranscriptViewport.tsx";
import { startMotionPreference } from "../../../src/preferences/MotionPreference.ts";
import { SessionClient } from "../../../src/sessions/SessionClient.ts";
import type { ToolDraft } from "../../../src/sessions/SessionEvents.ts";
import type {
  TranscriptRow,
  TranscriptWindow,
} from "../../../src/sessions/transcript/TranscriptProtocol.ts";
import {
  promptBlock,
  promptRow,
  textRowAndBlock,
  transcriptWindow,
} from "../transcript/TranscriptFixtureData.ts";
import "../../../src/base.css";
import "../../../src/chat/chat.css";

const client = new SessionClient(new URL(location.origin));
const target = { kind: "tail" } as const;
const waiting = {
  label: "Waiting for model",
  startedAt: new Date(Date.now() - 4_000).toISOString(),
};
const backgroundWait = {
  label: backgroundWaitLabel({ names: ["bash"], additionalCount: 0 }),
  startedAt: waiting.startedAt,
};
const drafts: ToolDraft[] = [
  {
    session: "session",
    boot: "boot",
    version: 1,
    executionId: "execution",
    requestId: "request",
    callId: "call-2",
    entryId: "call-2",
    name: "bash",
    order: 0,
    state: "drafting",
    argumentBytes: 2,
    head: "{}",
    tail: "",
  },
];

function calls(...states: ("completed" | "running" | "pending" | "skippedAgent" | "background")[]) {
  const rows = states.map((status, index): TranscriptRow => {
    const entryId = `call-${index}`;
    return {
      ...promptRow,
      entryOrder: index + 1,
      entry: {
        ...promptRow.entry,
        entry: { ...promptRow.entry.entry, entryId, kind: "tool" },
        tool: {
          requestId: "request",
          callId: entryId,
          name: status === "skippedAgent" ? "subagent" : "bash",
          started: status !== "pending" && status !== "skippedAgent",
          interrupted: false,
          background: status === "background",
          batchedWithPrevious: index > 0,
          batchedWithNext: index < states.length - 1,
          outcome: status === "completed" ? "completed" : null,
          isClosed: status === "completed" || status === "skippedAgent",
          startedAt: null,
          endedAt: null,
        },
      },
      toolLabel: { icon: "terminal", title: entryId, detail: null, path: null },
    };
  });
  const blocks = rows.map(({ entry, entryOrder }) => ({
    id: entry.entry.entryId,
    contentStamp: states[entryOrder - 1]!,
    entryOrder,
    kind: "tool" as const,
  }));
  return transcriptWindow([promptRow, ...rows], [promptBlock, ...blocks], 1);
}

const { row, block } = textRowAndBlock(1, "An unfinished reply", 1);
const from = {
  message: { ...promptRow.entry.entry, messageId: block.id, role: "assistant" as const },
  segmentIndex: 0,
  utf8Offset: 0,
};
const openText: TranscriptRow = {
  ...row,
  entry: {
    ...row.entry,
    entry: { ...row.entry.entry, executionId: "execution" },
    text: {
      from,
      availableThrough: { ...from, utf8Offset: 19 },
      isClosed: false,
      finalOutputCommitted: false,
    },
  },
};
const group = calls("completed", "completed");
const input = textRowAndBlock(3, "Queued message", 1);
const placed = transcriptWindow(
  [
    ...group.rows,
    {
      ...promptRow,
      entryOrder: 3,
      entry: { ...promptRow.entry, entry: { ...promptRow.entry.entry, entryId: "queued" } },
    },
  ],
  [...group.blocks, input.block],
  2,
);
const background = calls("background");
const newPhase = { ...waiting, startedAt: new Date().toISOString() };
const transcripts = {
  group,
  placed,
  restarted: group,
  draft: group,
  promoted: calls("completed", "completed", "running"),
  running: calls("running"),
  pending: calls("pending"),
  text: transcriptWindow([promptRow, openText], [promptBlock, block], 1),
  solo: calls("skippedAgent", "completed"),
  mixed: calls("completed", "skippedAgent", "completed"),
  backgroundModel: background,
  backgroundWait: background,
  blank: transcriptWindow(
    [promptRow, openText],
    [promptBlock, { ...block, id: "empty", markdown: null }],
    1,
  ),
  standalone: transcriptWindow([promptRow], [promptBlock], 1),
};

function activity(stage: keyof typeof transcripts) {
  if (stage === "backgroundWait") return backgroundWait;
  if (stage === "restarted") return newPhase;
  if (stage === "blank") return { ...newPhase, awaitingFirstBlock: true };
  return waiting;
}

function Fixture({ initialQueue }: { initialQueue: boolean }) {
  const [stage, setStage] = useState<keyof typeof transcripts>("group");
  const [queued, setQueued] = useState(initialQueue);
  const [applied, setApplied] = useState<TranscriptWindow | null>(null);
  return (
    <>
      {(Object.keys(transcripts) as (keyof typeof transcripts)[]).map((next) => (
        <button key={next} onClick={() => setStage(next)}>
          {next}
        </button>
      ))}
      <button onClick={() => setQueued(!queued)}>queue</button>
      <main style={{ display: "grid", height: "480px", width: "720px" }}>
        <TranscriptViewport
          active
          activity={activity(stage)}
          liveExecutionId="execution"
          client={client}
          sessionId="session"
          window={transcripts[stage]}
          target={target}
          position={undefined}
          appliedWindow={applied}
          streamingEpoch="watch"
          drafts={stage === "draft" ? drafts : undefined}
          validateViewport={() => true}
          onApplied={setApplied}
          onIncomplete={() => {}}
          onPositionChange={() => {}}
          onSeek={() => {}}
        >
          <>
            {queued && stage !== "placed" && (
              <section class="chat-pending-inputs" aria-label="Queued inputs">
                <div class="chat-pending-inputs-label">Queued</div>
                <PendingInputBubble preview="Queued message" removalStatus={undefined} />
              </section>
            )}
          </>
        </TranscriptViewport>
      </main>
    </>
  );
}

declare global {
  interface Window {
    resetActivity: (queued: boolean) => void;
  }
}

startMotionPreference();
const animate = Element.prototype.animate;
window.resetActivity = (queued) => {
  render(null, document.body);
  Element.prototype.animate = animate;
  waiting.startedAt = new Date(Date.now() - 4_000).toISOString();
  backgroundWait.startedAt = waiting.startedAt;
  newPhase.startedAt = new Date().toISOString();
  render(<Fixture initialQueue={queued} />, document.body);
};
