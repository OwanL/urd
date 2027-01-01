import assert from "node:assert/strict";
import test from "node:test";
import {
  isOptionNavigationKey,
  nextOptionIndex,
} from "../../src/controls/input/OptionNavigation.ts";

void test("vertical option navigation moves one row and wraps both ways", () => {
  assert.equal(nextOptionIndex("ArrowDown", 1, 3), 2);
  assert.equal(nextOptionIndex("ArrowUp", 1, 3), 0);
  assert.equal(nextOptionIndex("ArrowDown", 2, 3), 0);
  assert.equal(nextOptionIndex("ArrowUp", 0, 3), 2);
});

void test("vertical option navigation enters at the appropriate edge and handles empty lists", () => {
  assert.equal(nextOptionIndex("ArrowDown", -1, 3), 0);
  assert.equal(nextOptionIndex("ArrowUp", -1, 3), 2);
  assert.equal(nextOptionIndex("Home", 1, 3), 0);
  assert.equal(nextOptionIndex("End", 1, 3), 2);
  for (const key of ["ArrowDown", "ArrowUp", "Home", "End"] as const) {
    assert.equal(nextOptionIndex(key, -1, 0), -1);
    assert.equal(nextOptionIndex(key, 0, 1), 0);
  }
  for (const key of ["Tab", "Enter", "ArrowLeft", "ArrowRight", "Escape"])
    assert.equal(isOptionNavigationKey(key), false);
});
