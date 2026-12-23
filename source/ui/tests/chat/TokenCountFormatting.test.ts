import assert from "node:assert/strict";
import { test } from "node:test";
import { contextMeter, formatTokenCount } from "../../src/chat/TokenCountFormatting.ts";

void test("context stays compact and distinguishes unknown from zero", () => {
  assert.equal(formatTokenCount(null), "?");
  assert.equal(formatTokenCount(0), "0");
  assert.equal(formatTokenCount(999), "999");
  assert.equal(formatTokenCount(123_456), "123.5k");
  assert.equal(formatTokenCount(200_000), "200k");
});

void test("context severity uses unrounded counts and needs both usage and capacity", () => {
  const measured = (usedTokens: number) => ({ usedTokens, source: "measured" as const });
  assert.equal(contextMeter(measured(69_999), 100_000).level, undefined);
  assert.equal(contextMeter(measured(70_000), 100_000).level, "warning");
  assert.equal(contextMeter(measured(84_999), 100_000).level, "warning");
  assert.equal(contextMeter(measured(85_000), 100_000).level, "critical");
  assert.equal(contextMeter(measured(100), 0).level, undefined);
  assert.equal(contextMeter(null, 100).label, "Context window: ?/100");
  assert.equal(contextMeter(measured(100), null).label, "Context window: 100/?");
  assert.equal(contextMeter(null, null).label, "Context window: ?/?");
});
