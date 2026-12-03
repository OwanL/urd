import { strict as assert } from "node:assert";
import { test } from "node:test";
import type { SessionMetricsValue } from "../../../sessions/SessionMetrics.ts";
import { WorkingSessionMetricsStore } from "../../../workspace/WorkingSessionMetricsStore.ts";
import { workingSessionMetrics } from "../../../workspace/tabs/WorkingSessionMetricsPresentation.ts";

function snapshot(fenced: boolean): NonNullable<SessionMetricsValue["metrics"]> {
  return {
    admissionFenced: fenced,
    workingTime: {
      completedMilliseconds: 60_000,
      startedAt: "2026-01-01T00:00:00Z",
      hasUnknownDuration: false,
    },
    contextUsage: { usedTokens: 2500, source: "estimated" },
    contextWindow: 100_000,
  };
}

function usage(unknownRequests: number): NonNullable<SessionMetricsValue["usage"]> {
  return {
    totals: { costUsd: 1.5, requests: 2, unknownRequests, estimatedRequests: 1, activeRequests: 0 },
    totalsComplete: true,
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

void test("values received before the menu opens are scoped to their registered session", () => {
  const store = new WorkingSessionMetricsStore();
  const pushed = {
    metrics: snapshot(false),
    usage: usage(0),
    snapshotFailed: false,
    usageFailed: false,
  };
  store.set("a", pushed);
  assert.equal(store.get("a"), pushed);
  assert.equal(store.get("b"), null);
  let updates = 0;
  const unsubscribe = store.subscribe("a", () => updates++);
  store.set("b", pushed);
  assert.equal(updates, 0);
  store.retain(new Set(["b"]));
  assert.equal(store.get("a"), null);
  assert.equal(updates, 1);
  unsubscribe();
  store.set("a", pushed);
  store.clear();
  assert.equal(store.get("a"), null);
  assert.equal(store.get("b"), null);
  assert.equal(updates, 1);
});
