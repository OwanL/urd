import { render } from "preact";
import "../../base.css";
import { VirtualTranscript } from "../../chat/transcript/VirtualTranscript.tsx";
import type { TranscriptDisplay } from "../../chat/transcript/TranscriptDisplay.ts";
import type { SessionClient } from "../../sessions/SessionClient.ts";
import type { TranscriptPositionWindow } from "../../sessions/transcript/Messages.ts";

const entryCount = 2400;
const entryWeight = 600;
const windowSize = 60;
const reads: { fraction: number; startedAt: number }[] = [];

function positionWindow(fraction: number): TranscriptPositionWindow {
  const rank = Math.min(entryCount - 1, Math.floor(fraction * entryCount));
  const start = Math.max(0, Math.min(entryCount - windowSize, rank - windowSize / 2));
  const entries = Array.from({ length: windowSize }, (_, offset) => {
    const currentRank = start + offset;
    const entryId = `row-${currentRank}`;
    const entry = {
      executionId: "execution",
      entryId,
      kind: "text",
      historyRevision: 1,
    };
    const cursor = {
      message: {
        executionId: "execution",
        messageId: entryId,
        role: "assistant",
        historyRevision: 1,
      },
      segmentIndex: 0,
      utf8Offset: 0,
    };
    return {
      position: {
        ...entry,
        rank: currentRank,
        prefixWeight: currentRank * entryWeight,
        weight: entryWeight,
      },
      descriptor: {
        entry,
        createdAt: null,
        tool: null,
        text: {
          from: cursor,
          availableThrough: cursor,
          isClosed: true,
          finalOutputCommitted: true,
        },
      },
    };
  });
  return {
    state: {
      sessionId: "virtual-transcript-scroll",
      historyRevision: 1,
      positionVersion: 1,
      entryCount,
      totalWeight: entryCount * entryWeight,
    },
    target: entries[rank - start]!.position,
    entries,
    toolLabels: {},
    hasBefore: start > 0,
    hasAfter: start + windowSize < entryCount,
    settlements: [],
  } as TranscriptPositionWindow;
}

const client = {
  locatePosition: async (
    _sessionId: string,
    _revision: number,
    fraction: number,
    signal?: AbortSignal,
  ) => {
    reads.push({ fraction, startedAt: performance.now() });
    // Keep a read in flight while programmatic scroll updates coalesce behind it.
    await new Promise((resolve) => setTimeout(resolve, 45));
    signal?.throwIfAborted();
    return positionWindow(fraction);
  },
} as unknown as SessionClient;

const display = {
  MessageBody: ({ entry }: { entry: { entryId: string } }) => (
    <div class="transcript-scroll-row" data-row={entry.entryId} style={{ height: "60px" }}>
      {entry.entryId}
    </div>
  ),
} as unknown as TranscriptDisplay;

Object.assign(window, {
  virtualTranscriptScroll: {
    reads,
    resetReads: () => reads.splice(0),
  },
});

render(
  <div style={{ display: "flex", height: "100%" }}>
    <VirtualTranscript
      sessionId="virtual-transcript-scroll"
      streamId={null}
      historyRevision={1}
      notice={null}
      transcriptRemoval={null}
      visible
      client={client}
      display={display}
      navigation={undefined}
      onNavigationChange={() => {}}
    />
  </div>,
  document.body,
);
