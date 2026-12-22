import assert from "node:assert/strict";
import test from "node:test";
import {
  compactionSliderPosition,
  defaultCompactionTriggerTokenCount,
} from "../../src/preferences/CompactionTrigger.ts";

void test("compaction slider fits the default and rounds the thumb for existing overrides", () => {
  assert.equal(compactionSliderPosition(defaultCompactionTriggerTokenCount), 150_000);
  for (const [stored, position] of [
    [5_000, 40_000],
    [40_000, 40_000],
    [45_000, 45_000],
    [78_123, 80_000],
    [2_147_483_647, 300_000],
  ] as const) {
    assert.equal(compactionSliderPosition(stored), position);
  }
});
