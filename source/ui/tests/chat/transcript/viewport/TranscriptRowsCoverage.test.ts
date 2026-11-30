import assert from "node:assert/strict";
import test from "node:test";
import { windowCoversFraction } from "../../../../chat/transcript/viewport/TranscriptRows.ts";
import type { TranscriptPositionWindow } from "../../../../sessions/transcript/Messages.ts";

function position(prefixWeight: number, weight: number) {
  return {
    executionId: "e",
    entryId: String(prefixWeight),
    kind: "text" as const,
    historyRevision: 1,
    rank: prefixWeight,
    prefixWeight,
    weight,
  };
}

void test("metadata coverage looks ahead by viewport size without endlessly rereading short windows", () => {
  const first = position(200, 100);
  const last = position(700, 100);
  const window: TranscriptPositionWindow = {
    state: {
      sessionId: "s",
      historyRevision: 1,
      positionVersion: 1,
      entryCount: 1000,
      totalWeight: 1000,
    },
    target: first,
    entries: [first, last].map((entry) => ({
      position: entry,
      descriptor: { entry, createdAt: null, text: null, tool: null },
    })),
    toolLabels: {},
    hasBefore: true,
    hasAfter: true,
    settlements: [],
  };
  assert.equal(windowCoversFraction(window, 0.32, 100), false);
  assert.equal(windowCoversFraction(window, 0.36, 100), true);
  assert.equal(windowCoversFraction(window, 0.64, 100), true);
  assert.equal(windowCoversFraction(window, 0.68, 100), false);
  assert.equal(
    windowCoversFraction(window, 0.25, 0),
    true,
    "raw coverage accepts a nearby moving target",
  );
  assert.equal(windowCoversFraction(window, 0.5, 10000), true, "short windows remain coverable");
  assert.equal(windowCoversFraction({ ...window, hasBefore: false }, 0, 100), true);
  assert.equal(windowCoversFraction({ ...window, hasAfter: false }, 1, 100), true);
});
