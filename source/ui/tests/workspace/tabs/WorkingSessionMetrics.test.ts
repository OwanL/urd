import { strict as assert } from "node:assert";
import { test } from "node:test";
import type { SessionSnapshot } from "../../../sessions/SessionSnapshot.ts";
import type { UsageSummary } from "../../../usage/Usage.ts";
import { workingSessionMetrics } from "../../../workspace/tabs/WorkingSessionMetricsPresentation.ts";

function snapshot(fenced: boolean): SessionSnapshot {
  return {
    admissionFenced: fenced,
    workingTime: {
      completedMilliseconds: 60_000,
      startedAt: "2026-01-01T00:00:00Z",
      hasUnknownDuration: false,
    },
    contextUsage: { usedTokens: 2500, source: "estimated" },
    latestLlmSelection: { contextWindow: 100_000 },
  } as SessionSnapshot;
}

function usage(unknownRequests: number): UsageSummary {
  return {
    totals: { costUsd: 1.5, requests: 2, unknownRequests, estimatedRequests: 1, activeRequests: 0 },
    breakdown: [],
    history: [],
    recent: [],
  };
}

void test("metrics retain estimates and incomplete cost and stop a fenced clock", () => {
  const now = Date.parse("2026-01-01T00:01:00Z");
  const active = workingSessionMetrics(snapshot(false), usage(1), now);
  assert.equal(active.duration, "2m");
  assert.equal(active.contextValue, "~2.5k/100k");
  assert.equal(active.cost, "$1.50");
  assert.equal(active.partialCost, true);
  assert.equal(active.estimatedCost, true);
  const fenced = workingSessionMetrics(snapshot(true), usage(0), now);
  assert.equal(fenced.duration, "≥1m");
  assert.equal(fenced.incompleteTime, true);
});

void test("unknown and incomplete totals are not presented as zero", () => {
  const unknown = usage(2);
  unknown.totals.costUsd = 0;
  assert.equal(workingSessionMetrics(null, unknown, 0).cost, "—");
  assert.equal(workingSessionMetrics(null, { ...usage(0), totalsComplete: false }, 0).cost, "—");
  assert.equal(workingSessionMetrics(null, null, 0).contextValue, "?/?");
});
