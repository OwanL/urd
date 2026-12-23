import assert from "node:assert/strict";
import { test } from "node:test";
import { formatWorkingTime, workingMilliseconds } from "../../src/sessions/SessionWorkingTime.ts";

void test("working time adds only the active interval and settles without ticking", () => {
  const time = { completedMilliseconds: 65_000, startedAt: null, hasUnknownDuration: false };
  const now = Date.parse("2026-11-12T12:00:10Z");
  assert.equal(workingMilliseconds(time, now), 65_000);
  assert.equal(workingMilliseconds({ ...time, startedAt: "2026-11-12T12:00:00Z" }, now), 75_000);
  assert.equal(workingMilliseconds({ ...time, startedAt: "2026-11-12T12:00:20Z" }, now), 65_000);
});

void test("working time drops seconds after one minute and rounds down", () => {
  assert.equal(formatWorkingTime(-1), "0s");
  assert.equal(formatWorkingTime(999), "0s");
  assert.equal(formatWorkingTime(59_999), "59s");
  assert.equal(formatWorkingTime(60_000), "1m");
  assert.equal(formatWorkingTime(75_000), "1m");
  assert.equal(formatWorkingTime(3_599_999), "59m");
  assert.equal(formatWorkingTime(3_600_000), "1h 0m");
  assert.equal(formatWorkingTime(3_725_000), "1h 2m");
});
