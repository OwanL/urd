import assert from "node:assert/strict";
import test from "node:test";
import { transcriptViewportGeometry } from "../../../../chat/transcript/viewport/TranscriptGeometry.ts";
import { extendTranscriptTail } from "../../../../chat/transcript/viewport/TranscriptTail.ts";
import { TranscriptViewport } from "../../../../chat/transcript/viewport/TranscriptViewport.ts";
import type {
  MessageContentCursor,
  TranscriptPositionWindow,
} from "../../../../sessions/transcript/Messages.ts";

const first = { executionId: "run", entryId: "prompt", kind: "user", historyRevision: 7 } as const;
const last = { executionId: "run", entryId: "reply", kind: "text", historyRevision: 7 } as const;
const cursor: MessageContentCursor = {
  message: { executionId: "run", messageId: "reply", role: "assistant", historyRevision: 7 },
  segmentIndex: 0,
  utf8Offset: 0,
};
const tail = {
  descriptor: {
    entry: last,
    createdAt: null,
    tool: null,
    text: {
      from: cursor,
      availableThrough: { ...cursor, segmentIndex: 2 },
      isClosed: false,
      finalOutputCommitted: false,
    },
  },
  position: { ...last, rank: 1, weight: 300, prefixWeight: 260 },
};
const history: TranscriptPositionWindow = {
  state: {
    sessionId: "session",
    historyRevision: 7,
    positionVersion: 20,
    entryCount: 2,
    totalWeight: 560,
  },
  target: tail.position,
  entries: [
    {
      descriptor: { entry: first, text: null, tool: null, createdAt: null },
      position: { ...first, rank: 0, weight: 260, prefixWeight: 0 },
    },
    tail,
  ],
  toolLabels: {},
  hasAfter: false,
  hasBefore: false,
  settlements: [],
};
const coalesced = {
  executionId: "run",
  entryId: "reply",
  historyRevision: 7,
  throughSegment: 5,
  weight: 400,
};

void test("coalesced extents advance only the open tail and can replay over an ahead read", () => {
  const grown = extendTranscriptTail(history, coalesced)!;
  assert.equal(grown.state.positionVersion, 23);
  assert.equal(grown.state.totalWeight, 660);
  assert.equal(grown.entries[0], history.entries[0]);
  assert.equal(grown.target, grown.entries[1]!.position);
  assert.equal(grown.target?.prefixWeight, 260);
  assert.equal(grown.target?.weight, 400);
  assert.equal(grown.entries[1]!.descriptor.text?.availableThrough.segmentIndex, 5);
  assert.equal(extendTranscriptTail(grown, coalesced), grown);
  assert.equal(
    extendTranscriptTail(grown, { ...coalesced, throughSegment: 3, weight: 350 }),
    grown,
  );
  assert.equal(extendTranscriptTail(grown, { ...coalesced, historyRevision: 6 }), grown);
  assert.equal(extendTranscriptTail(grown, { ...coalesced, historyRevision: 8 }), null);
  assert.equal(extendTranscriptTail(history, { ...coalesced, weight: 301 }), null);
});

void test("off-tail extent leaves the reading anchor alone; seeking to latest adopts grown geometry", () => {
  const { entries, ...rest } = history;
  const historical = {
    ...rest,
    entries: entries.slice(0, 1),
    target: entries[0]!.position,
    hasAfter: true,
  };
  const profile = { version: 1 as const, pixelsPerWeight: 0.1 };
  const viewport = new TranscriptViewport(
    transcriptViewportGeometry("session", historical, profile),
  );
  viewport.recordAnchor({ entry: first, rank: 0, sourceCursor: null, viewportOffset: 14 });
  const anchor = viewport.snapshot().anchor;
  assert.equal(extendTranscriptTail(historical, coalesced), historical);
  assert.deepEqual(viewport.snapshot().anchor, anchor);
  assert.equal(viewport.snapshot().correctedTotalHeight, 56);

  viewport.jumpToLatest();
  const sought = extendTranscriptTail(history, coalesced)!;
  viewport.updateGeometry(transcriptViewportGeometry("session", sought, profile));
  assert.equal(viewport.snapshot().correctedTotalHeight, 66);
  assert.equal(viewport.snapshot().followsLatest, true);
});
