import assert from "node:assert/strict";
import test from "node:test";
import { formatLiveDuration } from "../../../src/chat/activity/LiveDuration.ts";
import {
  shortSubagentModel,
  subagentCostLabel,
  subagentElapsed,
} from "../../../src/chat/subagents/SubagentMetrics.ts";
import type { SubagentCall } from "../../../src/sessions/SubagentCall.ts";
import type { TranscriptToolFacts } from "../../../src/sessions/transcript/Messages.ts";

const missing = { usd: null, partial: false };
const tool: TranscriptToolFacts = {
  requestId: "request",
  callId: "call",
  name: "subagent",
  started: true,
  interrupted: false,
  background: true,
  batchedWithPrevious: false,
  batchedWithNext: false,
  outcome: null,
  isClosed: false,
  startedAt: "2026-11-28T09:58:00Z",
  endedAt: null,
};
const live: SubagentCall = {
  id: "child",
  parentId: "parent",
  title: "Child",
  titlePending: false,
  live: true,
  modelId: "claude-sonnet-4-6",
  startedAt: "2026-11-28T10:00:00Z",
  elapsedMilliseconds: null,
  durationIncomplete: false,
  cost: { own: missing, descendants: missing, total: missing, hasDescendants: false },
};

void test("live duration uses compact units across minute and hour boundaries", () => {
  assert.equal(formatLiveDuration(0), "0s");
  assert.equal(formatLiveDuration(59_999), "59s");
  assert.equal(formatLiveDuration(60_000), "1m 00s");
  assert.equal(formatLiveDuration(69_000), "1m 09s");
  assert.equal(formatLiveDuration(3_599_999), "59m 59s");
  assert.equal(formatLiveDuration(3_600_000), "1h 00m");
  assert.equal(formatLiveDuration(3_660_000), "1h 01m");
});

void test("subagent elapsed time uses the child's start and freezes at its measured duration", () => {
  const now = Date.parse("2026-11-28T10:00:24Z");
  assert.equal(subagentElapsed(live, tool, now).text, "24s");
  assert.equal(
    subagentElapsed({ ...live, priorElapsedMilliseconds: 30_000 }, tool, now).text,
    "54s",
  );
  assert.equal(
    subagentElapsed(
      { ...live, live: false, startedAt: null, priorElapsedMilliseconds: 30_000 },
      tool,
      now,
    ).text,
    "30s",
  );
  const settled = { ...live, startedAt: null, elapsedMilliseconds: 78_000, live: false };
  assert.deepEqual(subagentElapsed(settled, tool, now + 100_000), {
    text: "1m 18s",
    description: "Elapsed time: 1m 18s",
    running: false,
  });
  assert.equal(subagentElapsed(null, { ...tool, started: false }, now).description, "Queued");
  assert.equal(
    subagentElapsed(null, { ...tool, interrupted: true }, now).description,
    "Interrupted",
  );
  assert.equal(
    subagentElapsed({ ...settled, durationIncomplete: true }, tool, now).text,
    "≥1m 18s",
  );
  assert.equal(
    subagentElapsed({ ...settled, priorElapsedMilliseconds: 30_000 }, tool, now).text,
    "1m 18s",
  );
});

void test("subagent cost distinguishes missing, zero and partial pricing", () => {
  assert.equal(subagentCostLabel(missing), "—");
  assert.equal(subagentCostLabel({ usd: null, partial: true }), "—");
  assert.equal(subagentCostLabel({ usd: Number.NaN, partial: true }), "—");
  assert.equal(subagentCostLabel({ usd: Infinity, partial: true }), "—");
  assert.equal(subagentCostLabel({ usd: 0, partial: false }), "$0.00");
  assert.equal(subagentCostLabel({ usd: 0.004, partial: false }), "$0.00");
  assert.equal(subagentCostLabel({ usd: 0.005, partial: false }), "$0.01");
  assert.equal(subagentCostLabel({ usd: -0.004, partial: true }), "~$0.00");
  assert.equal(subagentCostLabel({ usd: -0.005, partial: true }), "~−$0.01");
  assert.equal(subagentCostLabel({ usd: 0.084, partial: true }), "~$0.08");
});

void test("narrow rows shorten known display prefixes without renaming other models", () => {
  assert.equal(shortSubagentModel("Claude Sonnet 4.6"), "Sonnet 4.6");
  assert.equal(shortSubagentModel("claude-haiku-4-5"), "haiku-4-5");
  assert.equal(shortSubagentModel("GPT-5.4 Mini"), "GPT-5.4 Mini");
});
