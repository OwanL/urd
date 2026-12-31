import assert from "node:assert/strict";
import test from "node:test";
import { workDisclosureLabel } from "../../../src/chat/transcript/WorkDisclosurePresentation.ts";

void test("formats finished work duration with seconds for minutes", () => {
  assert.equal(workDisclosureLabel(null), "Finished work");
  assert.equal(workDisclosureLabel(Number.NaN), "Finished work");
  assert.equal(workDisclosureLabel(0), "Worked for <1s");
  assert.equal(workDisclosureLabel(999), "Worked for <1s");
  assert.equal(workDisclosureLabel(1_000), "Worked for 1s");
  assert.equal(workDisclosureLabel(24_000), "Worked for 24s");
  assert.equal(workDisclosureLabel(138_000), "Worked for 2m 18s");
  assert.equal(workDisclosureLabel(3_723_000), "Worked for 1h 2m");
});
