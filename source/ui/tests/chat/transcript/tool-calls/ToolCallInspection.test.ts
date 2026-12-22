import assert from "node:assert/strict";
import test from "node:test";
import {
  formatInspectionDuration,
  formatInspectionTokens,
  inspectionPageLength,
  inspectionTextPage,
  stripSubagentReceipt,
} from "../../../../chat/transcript/tool-calls/ToolCallInspection.ts";

void test("bounds text pages without splitting surrogate pairs", () => {
  const text = `${"a".repeat(inspectionPageLength - 1)}😊tail`;
  const first = inspectionTextPage(text, 0);
  assert.equal(first.text.length, inspectionPageLength - 1);
  assert.equal(first.next, inspectionPageLength - 1);
  const second = inspectionTextPage(text, first.next!);
  assert.equal(second.text, "😊tail");
  assert.equal(second.hasPrevious, true);
  const middle = inspectionTextPage("A😊B", 2);
  assert.equal(middle.start, 1);
  assert.equal(middle.text, "😊B");
  const end = inspectionTextPage("short", 100);
  assert.equal(end.text, "");
  assert.equal(end.next, null);
});

void test("strips only returned subagent receipts", () => {
  const body = "subagent#2 completed:\nThis is report content.\n";
  for (const status of ["completed", "failed", "cancelled"]) {
    const output = `subagent#12 ${status}:\n${body}`;
    assert.equal(stripSubagentReceipt(output, true), body);
    assert.equal(stripSubagentReceipt(output, false), output);
  }
  for (const output of ["subagent#2 completed:", "ask_agent#2 completed:\nbody", "plain error\n"])
    assert.equal(stripSubagentReceipt(output, true), output);
});

void test("formats elapsed time and token totals", () => {
  assert.equal(formatInspectionDuration(180), "180ms");
  assert.equal(formatInspectionDuration(1400), "1.4s");
  assert.equal(formatInspectionDuration(12000), "12s");
  assert.equal(formatInspectionDuration(125000), "2m 5s");
  assert.equal(formatInspectionDuration(-1), null);
  assert.equal(formatInspectionTokens(142, 38), "142 in · 38 out");
  assert.equal(formatInspectionTokens(142, null), "142 in");
  assert.equal(formatInspectionTokens(null, null), null);
});
