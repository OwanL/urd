import assert from "node:assert/strict";
import test from "node:test";
import { TranscriptViewport } from "../../../../chat/transcript/viewport/TranscriptViewport.ts";
import { applyTranscriptWindow } from "../../../../chat/transcript/viewport/TranscriptWindowApplication.ts";
import type { TranscriptPositionWindow } from "../../../../sessions/transcript/Messages.ts";

const entry = { executionId: "run", entryId: "text", kind: "text" as const, historyRevision: 1 };
const restore = {
  restoreAnchor() {},
  cancelWidthRestore() {},
  discardRestoreForOtherRevision() {},
};
function geometry(positionVersion: number, entryCount = 2) {
  return {
    historyRevision: 1,
    positionVersion,
    entryCount,
    estimatedTotalHeight: entryCount * 100,
    weightedPositions: [{ entry, rank: 0, estimatedTop: 0 }],
  };
}
function windowOf(positionVersion: number, entryCount = 2): TranscriptPositionWindow {
  return {
    state: {
      sessionId: "s",
      historyRevision: 1,
      positionVersion,
      entryCount,
      totalWeight: entryCount,
    },
    target: null,
    entries: [],
    toolLabels: {},
    hasBefore: false,
    hasAfter: false,
    settlements: [],
  };
}
function measured() {
  const model = new TranscriptViewport(geometry(1));
  model.recordMeasurement({
    entry,
    rank: 0,
    afterSourceCursor: null,
    estimatedHeight: 100,
    measuredHeight: 150,
    generation: model.snapshot().generation,
  });
  return model;
}
void test("HTTP appends and tail changes preserve measurements", () => {
  const model = measured();
  applyTranscriptWindow(model, geometry(2), windowOf(2), 1, null, restore);
  assert.equal(model.snapshot().measurementCount, 1);
  applyTranscriptWindow(model, geometry(3, 3), windowOf(3, 3), 1, null, restore);
  assert.equal(model.snapshot().measurementCount, 1);
  assert.equal(model.snapshot().correctedTotalHeight, 350);
});
void test("removal invalidates even when appends restore the count or HTTP already observed the version", () => {
  const model = measured();
  applyTranscriptWindow(model, geometry(2), windowOf(2), 1, null, restore);
  const generation = model.snapshot().generation;
  applyTranscriptWindow(model, geometry(2), windowOf(2), 1, null, restore, true);
  assert.equal(model.snapshot().measurementCount, 0);
  assert.equal(model.snapshot().generation, generation + 1);
});
