import assert from "node:assert/strict";
import test from "node:test";
import type { UsageSummary, UsageTotals } from "../../src/usage/Usage.ts";
import {
  formatCostUsd,
  formatSummaryCost,
  formatUsageCost,
  usageColors,
} from "../../src/usage/UsagePresentation.ts";

const totals = (overrides: Partial<UsageTotals> = {}): UsageTotals => ({
  costUsd: 0,
  requests: 0,
  estimatedRequests: 0,
  unknownRequests: 0,
  activeRequests: 0,
  ...overrides,
});

const summary = (overrides: Partial<UsageSummary> = {}): UsageSummary => ({
  totals: totals(),
  breakdown: [],
  history: [],
  recent: [],
  ...overrides,
});

void test("USD formatting rounds to two decimals without negative zero", () => {
  assert.equal(formatCostUsd(0), "$0.00");
  assert.equal(formatCostUsd(1.2), "$1.20");
  assert.equal(formatCostUsd(0.126), "$0.13");
  assert.equal(formatCostUsd(0.01), "$0.01");
  assert.equal(formatCostUsd(0.0049), "$0.00");
  assert.equal(formatCostUsd(0.005), "$0.01");
  assert.equal(formatCostUsd(0.0000001), "$0.00");
  assert.equal(formatCostUsd(-0.004), "$0.00");
  assert.equal(formatCostUsd(-0.005), "−$0.01");
  assert.equal(formatCostUsd(-0), "$0.00");
  assert.equal(formatCostUsd(null), "—");
  assert.equal(formatCostUsd(Number.NaN), "—");
  assert.equal(formatCostUsd(Infinity), "—");
  assert.equal(formatCostUsd(-Infinity), "—");
});

void test("usage costs show a plain amount, or a dash when no amount is available", () => {
  assert.equal(formatUsageCost(totals()), "$0.00");
  assert.equal(formatUsageCost(totals({ requests: 2, unknownRequests: 2 })), "—");
  assert.equal(
    formatUsageCost(totals({ costUsd: 0.42, requests: 2, estimatedRequests: 1 })),
    "$0.42",
  );
  assert.equal(
    formatUsageCost(
      totals({ costUsd: 0.005, requests: 2, estimatedRequests: 2, unknownRequests: 2 }),
    ),
    "$0.01",
  );
});

void test("a partly covered closed-session range reads as a dash, not a false zero", () => {
  assert.equal(
    formatSummaryCost(summary({ totals: totals({ costUsd: 1.5, requests: 3 }) })),
    "$1.50",
  );
  assert.equal(
    formatSummaryCost(summary({ totalsComplete: false, totals: totals({ costUsd: 1.5 }) })),
    "—",
  );
  assert.equal(formatSummaryCost(summary({ totalsComplete: true, totals: totals() })), "$0.00");
});

void test("usage colors are deterministic, order-independent and distinct for small sets", () => {
  const keys = ["provider-a", "source-conversation", "source-other", "provider-b"];
  const colors = usageColors(keys);
  assert.deepEqual(usageColors([...keys].reverse()), colors);
  assert.equal(new Set(Object.values(colors)).size, keys.length);
  assert.equal(usageColors([keys[0]!])[keys[0]!], colors[keys[0]!]);
  assert.equal(Object.hasOwn(usageColors(["__proto__"]), "__proto__"), true);
});
