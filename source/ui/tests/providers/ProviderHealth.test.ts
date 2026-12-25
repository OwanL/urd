import assert from "node:assert/strict";
import test from "node:test";
import {
  noProviderHealth,
  probeLabel,
  providerHealthHasActiveIncidents,
  providerHealthNeedsPolling,
  providerWarningVisible,
  secondsUntil,
  type ProviderHealth,
} from "../../src/providers/ProviderHealth.ts";

function provider(overrides: Partial<ProviderHealth> = {}): ProviderHealth {
  return {
    id: "provider-1",
    name: "Example provider",
    state: "down",
    downSince: "2026-11-08T10:00:00.000Z",
    downForMs: 30_000,
    nextProbeAt: null,
    probeEligible: false,
    reason: "providerUnavailable",
    httpStatus: 503,
    waitingCount: 0,
    queuedRetryAt: null,
    outagePauseAt: null,
    affectedSessions: [],
    ...overrides,
  };
}

void test("provider warning appears at the threshold, not before it", () => {
  assert.equal(providerWarningVisible(noProviderHealth), false);
  assert.equal(providerWarningVisible([provider({ downForMs: 29_999 })]), false);
  assert.equal(providerWarningVisible([provider({ downForMs: 30_000 })]), true);
});

void test("slow streams do not imply a provider-wide outage", () => {
  const slowOnly = [
    provider({
      state: "healthy",
      downForMs: 0,
      slowStreams: [{ id: "session", agentCount: 1, pauseAt: "2026-11-08T10:10:00.000Z" }],
    }),
  ];
  assert.equal(providerWarningVisible(slowOnly), false);
  assert.equal(providerHealthNeedsPolling(slowOnly, true), false);
  assert.equal(providerHealthNeedsPolling(slowOnly, false), true);
  assert.equal(
    providerHealthNeedsPolling([provider({ state: "down" })], true),
    true,
    "provider outages still refresh retry timing",
  );
});

void test("transient retries keep provider health active and do not request polling with hints", () => {
  const retrying = [
    provider({ state: "healthy", retries: [{ id: "session", reason: "Server error" }] }),
  ];
  assert.equal(providerHealthHasActiveIncidents(retrying), true);
  assert.equal(providerHealthNeedsPolling(retrying, true), false);
  assert.equal(providerHealthHasActiveIncidents([provider({ state: "healthy" })]), false);
});

void test("provider warning clears immediately on recovery", () => {
  for (const state of ["recovering", "healthy"] as const) {
    assert.equal(
      providerWarningVisible([provider({ state, downForMs: 60_000 })]),
      false,
      `${state} provider should not keep the outage warning visible`,
    );
  }
  assert.equal(
    providerWarningVisible([
      provider({ id: "recovered", state: "healthy", downForMs: 60_000 }),
      provider({ id: "still-down", downForMs: 30_000 }),
    ]),
    true,
    "a separate provider still down should keep the warning visible",
  );
});

void test("probe countdown rounds up and becomes due at the scheduled instant", () => {
  const dueAt = "2026-11-08T10:00:10.000Z";
  const now = Date.parse("2026-11-08T10:00:00.000Z");
  assert.equal(secondsUntil(dueAt, now), 10);
  assert.equal(secondsUntil(dueAt, now + 9_001), 1);
  assert.equal(secondsUntil(dueAt, now + 10_000), 0);
  assert.equal(secondsUntil(dueAt, now + 15_000), 0);
  assert.equal(probeLabel(provider({ nextProbeAt: dueAt }), now), "Next retry in 10s");
  assert.equal(probeLabel(provider({ nextProbeAt: dueAt }), now + 9_001), "Next retry in 1s");
  assert.equal(probeLabel(provider({ nextProbeAt: dueAt }), now + 10_000), "Retry due");
});

void test("probe status distinguishes queued, eligible, and in-progress probes", () => {
  const now = Date.parse("2026-11-08T10:00:00.000Z");
  assert.equal(
    probeLabel(provider({ nextProbeAt: null, probeEligible: true }), now),
    "Waiting to probe",
  );
  assert.equal(
    probeLabel(provider({ nextProbeAt: null, probeEligible: false }), now),
    "Probe in progress",
  );
});
