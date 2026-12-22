import { strict as assert } from "node:assert";
import { test } from "node:test";
import type { SessionMetricsValue } from "../../../../src/sessions/SessionMetrics.ts";
import { WorkingSessionMetricsStore } from "../../../../src/workspace/activity/WorkingSessionMetricsStore.ts";
import { workingSessionMetrics } from "../../../../src/workspace/tabs/working-sessions/WorkingSessionMetricsPresentation.ts";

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

void test("compact metrics mark incomplete, estimated and stale values", () => {
  const now = Date.parse("2026-01-01T00:01:00Z");
  const value = {
    metrics: snapshot(false),
    usage: usage(1),
    snapshotFailed: false,
    usageFailed: false,
  };
  const active = workingSessionMetrics(value, now);
  assert.deepEqual(active.time, { text: "2m", uncertain: false, label: "Working time: 2m" });
  assert.deepEqual(active.cost, {
    text: "$1.50",
    uncertain: true,
    label: "Session API-equivalent cost: $1.50, incomplete, includes estimates",
  });
  const stale = workingSessionMetrics({ ...value, usageFailed: true, snapshotFailed: true }, now);
  assert.equal(stale.time.uncertain, true);
  assert.match(stale.time.label, /stale$/);
  assert.match(stale.cost.label, /stale$/);
  const inFlight = usage(0);
  inFlight.totals.estimatedRequests = 0;
  inFlight.totals.activeRequests = 1;
  assert.deepEqual(workingSessionMetrics({ ...value, usage: inFlight }, now).cost, {
    text: "$1.50",
    uncertain: true,
    label: "Session API-equivalent cost: $1.50, active requests",
  });
  const fenced = workingSessionMetrics({ ...value, metrics: snapshot(true) }, now);
  assert.deepEqual(fenced.time, {
    text: "1m",
    uncertain: true,
    label: "Working time: at least 1m",
  });
});

void test("unknown and incomplete totals are not presented as zero", () => {
  const unknown = usage(2);
  unknown.totals.costUsd = 0;
  for (const total of [unknown, { ...usage(0), totalsComplete: false }]) {
    const value = { metrics: null, usage: total, snapshotFailed: false, usageFailed: false };
    const metrics = workingSessionMetrics(value, 0);
    assert.equal(metrics.cost.text, "—");
    assert.equal(metrics.cost.uncertain, false);
    assert.match(metrics.cost.label, /Unavailable/);
  }
  assert.equal(workingSessionMetrics(null, 0).time.text, "—");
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
