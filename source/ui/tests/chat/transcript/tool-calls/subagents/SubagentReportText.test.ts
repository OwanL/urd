import { strict as assert } from "node:assert";
import { test } from "node:test";
import {
  subagentReportPreview,
  subagentReportText,
} from "../../../../../src/chat/transcript/tool-calls/subagents/SubagentReportText.ts";

void test("removes only the first receipt from a returned subagent report", () => {
  const body = "subagent#2 completed:\nThis is report content.\n";
  for (const status of ["completed", "failed", "cancelled"]) {
    const output = `subagent#12 ${status}:\n${body}`;
    assert.equal(subagentReportText(output, true), body);
    assert.equal(subagentReportText(output, false), output);
  }
  for (const output of ["subagent#2 completed:", "ask_agent#2 completed:\nbody", "plain error\n"])
    assert.equal(subagentReportText(output, true), output);
});

void test("timed reports use the exact body offset even when the body resembles a receipt", () => {
  const prefix = "subagent#1 completed:\nElapsed time: 66.2s\nOutput:\n";
  const body = "subagent#2 completed:\nThis is report content.";
  assert.equal(subagentReportText(`${prefix}${body}`, true, prefix.length), body);
  assert.equal(
    subagentReportText(`${prefix}${body}`, true),
    `Elapsed time: 66.2s\nOutput:\n${body}`,
  );
});

void test("limits previews without changing short reports", () => {
  assert.equal(subagentReportPreview("first\nsecond", 5), "first");
  assert.equal(subagentReportPreview("first\n", 10), "first\n");
  assert.equal(subagentReportPreview("A😊", 2), "A");
  assert.equal(subagentReportPreview("1\n2\n3\n4\n5\n6\n7", 100), "1\n2\n3\n4\n5\n6");
  assert.equal(subagentReportPreview("\n\n\n\n\n\nfirst report", 240), "first report");
  assert.equal(subagentReportPreview("\n\n\n\n\n\nfirst\nsecond", 240), "first\nsecond");
});
