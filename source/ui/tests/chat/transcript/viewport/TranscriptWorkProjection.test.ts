import assert from "node:assert/strict";
import test from "node:test";
import {
  expandedWork,
  forgetExpandedWork,
  toggleExpandedWork,
} from "../../../../chat/transcript/ExpandedWork.ts";
import { TranscriptViewport } from "../../../../chat/transcript/viewport/TranscriptViewport.ts";
import { transcriptViewportGeometry } from "../../../../chat/transcript/viewport/TranscriptGeometry.ts";
import {
  layoutProfile,
  topPadding,
} from "../../../../chat/transcript/viewport/TranscriptScrollLayout.ts";
import { positionedRows } from "../../../../chat/transcript/viewport/TranscriptRows.ts";
import {
  applyWorkProjection,
  engagedWorkAtSettlement,
} from "../../../../chat/transcript/viewport/TranscriptWorkProjection.ts";
import type {
  TranscriptEntryRef,
  TranscriptPositionWindow,
} from "../../../../sessions/transcript/Messages.ts";

const reasoning: TranscriptEntryRef = {
  executionId: "run",
  entryId: "reasoning",
  kind: "text",
  historyRevision: 1,
};
const tool: TranscriptEntryRef = { ...reasoning, entryId: "call", kind: "tool" };
const answer: TranscriptEntryRef = { ...reasoning, entryId: "answer" };
const cursor = { segmentIndex: 5, utf8Offset: 9 };

function windowOf(refs: TranscriptEntryRef[], folded = false): TranscriptPositionWindow {
  const entries = refs.map((entry, rank) => ({
    position: { ...entry, rank, prefixWeight: rank * 256, weight: 256 },
    descriptor: { entry, text: null, tool: null, createdAt: null },
    ...(folded &&
      entry === reasoning && {
        work: { executionId: entry.executionId, firstEntry: entry, first: true, workingMs: null },
      }),
  }));
  return {
    state: {
      sessionId: "chat",
      historyRevision: 1,
      positionVersion: 6,
      entryCount: entries.length,
      totalWeight: 256 * entries.length,
    },
    target: entries[0]!.position,
    entries,
    workVersion: folded ? 1 : 0,
    toolLabels: {},
    settlements: [],
    hasAfter: false,
    hasBefore: false,
  };
}
const live = windowOf([reasoning, tool, answer]);
const closed = windowOf([reasoning, answer], true);
const geometry = (window: TranscriptPositionWindow) =>
  transcriptViewportGeometry("chat", window, layoutProfile);

void test("settlement redirects a hidden anchor to the opener but keeps a visible answer's source cursor", () => {
  const model = new TranscriptViewport(geometry(live));
  model.jumpToAnchor({ entry: tool, rank: 1, viewportOffset: -8, sourceCursor: null });
  const correction = applyWorkProjection(model, geometry(closed), closed, null, null, []);
  assert.equal(model.snapshot().anchor?.entry.entryId, reasoning.entryId);
  assert.equal(model.snapshot().anchor?.viewportOffset, 0);
  assert.equal(correction, topPadding);

  // Even when the first row keeps its identity, its old body may be much taller than the button.
  model.jumpToAnchor({ entry: reasoning, rank: 0, viewportOffset: -160, sourceCursor: cursor });
  assert.equal(applyWorkProjection(model, geometry(closed), closed, null, null, []), topPadding);
  assert.equal(model.snapshot().anchor?.sourceCursor, null);

  const readingAnswer = new TranscriptViewport(geometry(live));
  readingAnswer.jumpToAnchor({ entry: answer, rank: 2, viewportOffset: -12, sourceCursor: cursor });
  applyWorkProjection(readingAnswer, geometry(closed), closed, null, null, []);
  assert.equal(readingAnswer.snapshot().anchor?.rank, 1);
  assert.equal(readingAnswer.snapshot().anchor?.viewportOffset, -12);
  assert.deepEqual(readingAnswer.snapshot().anchor?.sourceCursor, cursor);
});

void test("a settled run does not fold a selected or focused tool away from the reader", () => {
  const rows = positionedRows(live);
  assert.equal(engagedWorkAtSettlement(closed, [rows[1]!], []), tool);
  assert.equal(engagedWorkAtSettlement(closed, [rows[0]!], []), reasoning);
  assert.equal(engagedWorkAtSettlement(closed, [rows[2]!], []), null);
  assert.equal(engagedWorkAtSettlement(closed, [rows[0]!], ["run"]), null);
  assert.equal(engagedWorkAtSettlement(closed, [], []), null);
});

void test("only explicit work choices outlive the chat viewport, never its session or revision", () => {
  toggleExpandedWork("one", 1, "a");
  toggleExpandedWork("one", 1, "b");
  assert.deepEqual(expandedWork("two", 1), []);
  assert.deepEqual(expandedWork("one", 1), ["a", "b"]);
  toggleExpandedWork("one", 1, "a");
  assert.deepEqual(expandedWork("one", 1), ["b"]);
  assert.deepEqual(expandedWork("one", 2), []);
  toggleExpandedWork("two", 2, "c");
  forgetExpandedWork("two");
  assert.deepEqual(expandedWork("two", 2), []);
});
