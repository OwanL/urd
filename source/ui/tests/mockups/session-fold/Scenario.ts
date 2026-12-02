import type {
  ToolCallLabel,
  ToolCallTranscript,
  TranscriptPositionWindow,
  TranscriptToolFacts,
} from "../../../sessions/transcript/Messages.ts";

type Work = {
  readonly tool: TranscriptToolFacts;
  readonly label: ToolCallLabel;
  readonly payload: ToolCallTranscript;
};
export type Turn = {
  readonly id: string;
  readonly prompt: string;
  readonly answer: string;
  readonly duration: string;
  readonly startedAt: string;
  readonly work: readonly Work[];
};
const makeWork = (
  id: string,
  icon: ToolCallLabel["icon"],
  title: string,
  input: string,
  output: string,
): Work => ({
  tool: {
    requestId: `request-${id}`,
    callId: id,
    name: icon === "terminal" ? "bash" : "read",
    started: true,
    interrupted: false,
    background: false,
    batchedWithPrevious: false,
    batchedWithNext: false,
    outcome: "completed",
    isClosed: true,
    startedAt: null,
    endedAt: null,
  },
  label: { icon, title, detail: null, path: null },
  payload: {
    input,
    output,
    truncated: false,
    projectionFinal: true,
    inputTokens: null,
    outputTokens: null,
  },
});
const longWork = [
  [
    "terminal",
    "Find navigation storage",
    "grep -R -n 'savedAnchor' source/ui/chat/transcript",
    "TranscriptNavigationStorage.ts:42: savedAnchor",
  ],
  [
    "read",
    "TranscriptNavigationStorage.ts",
    "Read TranscriptNavigationStorage.ts",
    "Stores the entry identity and source offset per session.",
  ],
  [
    "read",
    "useTranscriptNavigation.ts",
    "Read useTranscriptNavigation.ts",
    "Restores a saved position when the session is opened.",
  ],
  [
    "terminal",
    "Find restore callers",
    "grep -R -n 'restorePosition' source/ui/chat",
    "TranscriptViewportNavigation.ts: restores the anchor",
  ],
  [
    "read",
    "TranscriptViewportNavigation.ts",
    "Read TranscriptViewportNavigation.ts",
    "Navigation waits for the target window before restoring.",
  ],
  [
    "read",
    "TranscriptPositionReader.ts",
    "Read TranscriptPositionReader.ts",
    "Locates a bounded window around a target position.",
  ],
  [
    "terminal",
    "Trace the initial window",
    "grep -n 'locatePosition' source/ui/chat/transcript/viewport/*.ts",
    "useTranscriptViewport.ts: locatePosition",
  ],
  [
    "read",
    "TranscriptWindowApplication.ts",
    "Read TranscriptWindowApplication.ts",
    "Applies window entries and updates measured geometry.",
  ],
  [
    "read",
    "TranscriptRetainedRows.ts",
    "Read TranscriptRetainedRows.ts",
    "Retains recently visible rows across window updates.",
  ],
  [
    "terminal",
    "Inspect cold-open tests",
    "grep -n 'reopen\|restore' source/ui/tests/chat/transcript/**/*.test.ts",
    "Navigation tests cover persisted anchors.",
  ],
  [
    "read",
    "TranscriptNavigationStorage.test.ts",
    "Read TranscriptNavigationStorage.test.ts",
    "Checks storage round trips and invalid values.",
  ],
  [
    "read",
    "TranscriptViewport.test.ts",
    "Read TranscriptViewport.test.ts",
    "Checks viewport positioning as rows are measured.",
  ],
  [
    "terminal",
    "Run navigation tests",
    "node --test tests/chat/transcript/navigation/*.test.ts",
    "Tests passed.",
  ],
  [
    "terminal",
    "Run viewport tests",
    "node --test tests/chat/transcript/viewport/TranscriptViewport.test.ts",
    "Tests passed.",
  ],
  [
    "read",
    "TranscriptTail.ts",
    "Read TranscriptTail.ts",
    "Tail following is tracked separately from a saved reading position.",
  ],
  [
    "terminal",
    "Check history load ordering",
    "grep -n 'hasBefore\|hasAfter' source/ui/chat/transcript/viewport/TranscriptWindowApplication.ts",
    "Window bounds are updated after the request resolves.",
  ],
  [
    "read",
    "TranscriptScrollLayout.ts",
    "Read TranscriptScrollLayout.ts",
    "Scroll offsets are reconciled against measured rows.",
  ],
  [
    "read",
    "TranscriptGeometry.ts",
    "Read TranscriptGeometry.ts",
    "Maps measured rows to scroll positions.",
  ],
  [
    "read",
    "TranscriptMeasurements.ts",
    "Read TranscriptMeasurements.ts",
    "Caches measured row heights for the current revision.",
  ],
  [
    "terminal",
    "Find source-position capture",
    "grep -R -n registerSource source/ui/chat/transcript",
    "VirtualEntry.tsx registers source capture for message bodies.",
  ],
  [
    "read",
    "VirtualEntry.tsx",
    "Read VirtualEntry.tsx",
    "Message bodies register capture and restoration callbacks.",
  ],
  [
    "read",
    "TranscriptContentReader.ts",
    "Read TranscriptContentReader.ts",
    "Reads bounded pages of message text.",
  ],
  [
    "terminal",
    "Check visibility tests",
    "grep -n restore source/ui/tests/browser/TranscriptVisibility.browser.ts",
    "Visibility tests exercise switching between transcript views.",
  ],
  [
    "read",
    "TranscriptViewportGeometry.ts",
    "Read TranscriptViewportGeometry.ts",
    "Viewport geometry accounts for measured and estimated heights.",
  ],
  [
    "terminal",
    "Check navigation state",
    "grep -n anchor source/ui/chat/transcript/navigation/useTranscriptNavigation.ts",
    "The anchor is retained independently of the tail state.",
  ],
  [
    "terminal",
    "Review the changed paths",
    "git diff -- source/ui/chat/transcript",
    "No local changes.",
  ],
] as const;
export const sessions: readonly {
  readonly id: string;
  readonly title: string;
  readonly turns: readonly Turn[];
}[] = [
  {
    id: "7c5a8a11-765d-4e45-a912-000000000001",
    title: "Transcript position after reopening",
    turns: [
      {
        id: "position-basics",
        prompt: "What does Urd save when I scroll up?",
        answer:
          "It remembers the message you were reading and your position within it. Following the latest reply is tracked separately, so new messages do not automatically pull you away.",
        duration: "24s",
        startedAt: "2026-12-01T09:14:00Z",
        work: [
          makeWork(
            "basics-1",
            "read",
            "TranscriptNavigationStorage.ts",
            "Read TranscriptNavigationStorage.ts",
            "Saved navigation includes an entry and source position.",
          ),
          makeWork(
            "basics-2",
            "read",
            "TranscriptTail.ts",
            "Read TranscriptTail.ts",
            "Follow-tail state is separate from the reading anchor.",
          ),
          makeWork(
            "basics-3",
            "terminal",
            "Check navigation tests",
            "node --test tests/chat/transcript/navigation/*.test.ts",
            "Tests passed.",
          ),
        ],
      },
      {
        id: "cold-reopen",
        prompt:
          "Does that position survive closing and reopening a tab? Please trace the cold-open path.",
        answer:
          "The reading anchor is persisted per chat, so it can be restored after a cold reopen as well as when returning to a tab in memory. The viewport first locates a window around the saved entry, then reconciles the position as rows are measured. Tail following is a separate state.\n\nThe navigation and viewport tests cover the storage and positioning pieces; a browser-level cold-reopen check would give extra confidence about their timing together.",
        duration: "2m 18s",
        startedAt: "2026-12-01T09:16:00Z",
        work: longWork.map(([icon, title, input, output], index) =>
          makeWork(`reopen-${index + 1}`, icon, title, input, output),
        ),
      },
    ],
  },
  {
    id: "7c5a8a11-765d-4e45-a912-000000000002",
    title: "Release checklist review",
    turns: [
      {
        id: "release-review",
        prompt: "Review the release checklist for anything we should verify before shipping.",
        answer:
          "The checklist covers the build and smoke tests. Before shipping, also verify the migration against a copy of production data and confirm the rollback owner is available. Record the final version and the outcome of the smoke test in the release notes.",
        duration: "47s",
        startedAt: "2026-11-27T03:42:00Z",
        work: [
          makeWork(
            "release-1",
            "read",
            "Release checklist",
            "Read docs/release-checklist.md",
            "Build, test, deploy and smoke-test the release.",
          ),
          makeWork(
            "release-2",
            "terminal",
            "Find migration notes",
            "grep -n 'migration\|rollback' docs/*.md",
            "Migration notes describe the rollback procedure.",
          ),
          makeWork(
            "release-3",
            "read",
            "Deployment guide",
            "Read docs/deployment.md",
            "Record the release version and deployment owner.",
          ),
        ],
      },
    ],
  },
];

export function positionWindow(
  sessionId: string,
  fraction: number,
  anchorId?: string,
): TranscriptPositionWindow {
  const session = sessions.find((item) => item.id === sessionId);
  if (!session) throw new Error(`Unknown session: ${sessionId}`);
  const weight = 600;
  const entries = session.turns.flatMap((turn, turnIndex) =>
    (["user", "text"] as const).map((kind, offset) => {
      const entryId = `${turn.id}-${kind}`;
      const entry = { executionId: `execution-${turn.id}`, entryId, kind, historyRevision: 1 };
      const cursor = {
        message: {
          executionId: entry.executionId,
          messageId: entryId,
          role: kind === "user" ? ("user" as const) : ("assistant" as const),
          historyRevision: 1,
        },
        segmentIndex: 0,
        utf8Offset: 0,
      };
      const rank = turnIndex * 2 + offset;
      return {
        position: { ...entry, rank, prefixWeight: rank * weight, weight },
        descriptor: {
          entry,
          createdAt: turn.startedAt,
          text: {
            from: cursor,
            availableThrough: {
              ...cursor,
              utf8Offset: new TextEncoder().encode(kind === "user" ? turn.prompt : turn.answer)
                .length,
            },
            isClosed: true,
            finalOutputCommitted: true,
          },
          tool: null,
          ...(kind === "user"
            ? {
                response: {
                  modelId: "gpt-5.4",
                  reasoningEffort: "high",
                  startedAt: turn.startedAt,
                },
              }
            : {}),
        },
      };
    }),
  );
  const anchored =
    anchorId === undefined
      ? -1
      : entries.findIndex(({ position }) => position.entryId === anchorId);
  const rank =
    anchored >= 0
      ? anchored
      : Math.min(
          entries.length - 1,
          Math.max(0, Math.floor((Number.isFinite(fraction) ? fraction : 0) * entries.length)),
        );
  return {
    state: {
      sessionId,
      historyRevision: 1,
      positionVersion: 1,
      entryCount: entries.length,
      totalWeight: entries.length * weight,
    },
    target: entries[rank]?.position ?? null,
    entries,
    toolLabels: {},
    hasBefore: false,
    hasAfter: false,
    settlements: [],
  };
}

export function toolPayload(sessionId: string, callId: string): ToolCallTranscript {
  const work = sessions
    .find((session) => session.id === sessionId)
    ?.turns.flatMap((turn) => turn.work)
    .find((item) => item.tool.callId === callId);
  if (!work) throw new Error(`Unknown tool call: ${sessionId}/${callId}`);
  return work.payload;
}
