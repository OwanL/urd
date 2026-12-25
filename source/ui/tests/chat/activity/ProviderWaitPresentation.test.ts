import assert from "node:assert/strict";
import test from "node:test";
import {
  pauseLabel,
  providerWaitRows,
} from "../../../src/chat/activity/ProviderWaitPresentation.ts";
import type { ProviderHealth } from "../../../src/providers/ProviderHealth.ts";
import type { SessionPause } from "../../../src/sessions/SessionSnapshot.ts";

const sessionId = "10000000-0000-0000-0000-000000000001";
const now = Date.parse("2026-11-27T04:00:00.000Z");

function clock(timestamp: string): string {
  const date = new Date(timestamp);
  return `${String(date.getHours()).padStart(2, "0")}:${String(date.getMinutes()).padStart(2, "0")}`;
}

function provider(overrides: Partial<ProviderHealth> = {}): ProviderHealth {
  return {
    id: "provider-1",
    name: "Local model",
    state: "down",
    downSince: null,
    downForMs: 0,
    nextProbeAt: null,
    probeEligible: false,
    reason: null,
    httpStatus: null,
    waitingCount: 0,
    queuedRetryAt: null,
    outagePauseAt: null,
    affectedSessions: [],
    ...overrides,
  };
}

void test("paused execution labels distinguish provider causes and preserve agent counts", () => {
  const pause = (reason: SessionPause["reason"], overrides: Partial<SessionPause> = {}) =>
    pauseLabel({
      reason,
      providerId: "provider-1",
      providerName: "Local model",
      agentCount: 1,
      ...overrides,
    });

  assert.equal(
    pause("outage"),
    "1 agent paused: no complete reply from Local model. Retrying may incur another charge.",
  );
  assert.equal(
    pause("quota", { agentCount: 3 }),
    "Paused: Local model quota or billing limit reached. 3 agents paused.",
  );
  assert.equal(
    pause("interrupted", { providerName: null, agentCount: 0 }),
    "Paused: Run interrupted. 0 agents paused.",
  );
  assert.equal(
    pause("outage", { providerName: "", agentCount: 2 }),
    "2 agents paused: no complete reply from Provider. Retrying may incur another charge.",
  );
  assert.equal(
    pause("outage", { streamTimeout: "model", agentCount: 2 }),
    "2 agents paused: no model progress from Local model for 10 minutes.",
  );
  assert.equal(
    pause("outage", { streamTimeout: "transport", agentCount: 3 }),
    "3 agents paused: no data from Local model for 45 seconds after one automatic retry.",
  );
  assert.equal(
    pause("outage", { streamTimeout: "model", providerName: null }),
    "1 agent paused: no model progress from Provider for 10 minutes.",
  );
});

void test("provider wait rows show retry attempt, countdown and impending pause only for affected session", () => {
  const row = providerWaitRows(
    [
      provider({
        queuedRetryAt: "2026-11-27T04:00:12.000Z",
        outagePauseAt: "2026-11-27T04:10:00.000Z",
        affectedSessions: [
          { id: sessionId, title: "Current chat", agentCount: 2, retrying: true, retryAttempt: 3 },
        ],
      }),
    ],
    sessionId,
    now,
  );

  assert.equal(row.length, 1);
  assert.deepEqual(row[0], {
    id: "provider-1",
    lead: "Waiting on Local model: unavailable.",
    timing: "Retrying (attempt 3, next in 12s).",
    announcement: `Retrying (attempt 3, next retry at ${clock("2026-11-27T04:00:12.000Z")}).`,
    pause: `Will pause at ${clock("2026-11-27T04:10:00.000Z")} if it doesn’t recover.`,
  });
  assert.deepEqual(
    providerWaitRows(
      [
        provider({
          affectedSessions: [
            {
              id: "another-session",
              title: null,
              agentCount: 1,
              retrying: false,
              retryAttempt: null,
            },
          ],
        }),
      ],
      sessionId,
      now,
    ),
    [],
  );
});

void test("provider retries show only for the owning chat and remain independent of pauses", () => {
  const retrying = provider({
    name: "OpenAI",
    state: "healthy",
    retries: [
      { id: sessionId, reason: "WebSocket closed: service restart (1012)" },
      { id: sessionId, reason: "Server error" },
      { id: "another-session", reason: "Server error" },
    ],
  });

  assert.deepEqual(providerWaitRows([retrying], sessionId, now), [
    {
      id: `provider-1/retry/${sessionId}/0`,
      lead: "OpenAI: WebSocket closed: service restart (1012).",
      timing: "Retrying over HTTPS.",
      announcement: "Retrying over HTTPS.",
      pause: null,
    },
    {
      id: `provider-1/retry/${sessionId}/1`,
      lead: "OpenAI: Server error.",
      timing: "Retrying over HTTPS.",
      announcement: "Retrying over HTTPS.",
      pause: null,
    },
  ]);
  assert.deepEqual(providerWaitRows([retrying], "unrelated-session", now), []);
  assert.deepEqual(
    providerWaitRows([retrying], sessionId, now, false).map(({ id }) => id),
    [`provider-1/retry/${sessionId}/0`, `provider-1/retry/${sessionId}/1`],
    "retry rows remain independent of slow-stream visibility",
  );
});

void test("slow-stream warnings are session-specific and coexist with provider waits", () => {
  const slow = provider({
    state: "healthy",
    affectedSessions: [
      { id: sessionId, title: "Current chat", agentCount: 1, retrying: true, retryAttempt: 2 },
    ],
    slowStreams: [
      { id: sessionId, agentCount: 2, pauseAt: "2026-11-27T04:10:00.000Z" },
      { id: "another-session", agentCount: 1, pauseAt: "2026-11-27T04:11:00.000Z" },
    ],
  });

  const rows = providerWaitRows([slow], sessionId, now);
  assert.equal(rows.length, 2);
  assert.deepEqual(rows[1], {
    id: "provider-1/slow-stream",
    lead: "Waiting on Local model.",
    timing: "No model progress for at least 2 minutes (2 agents).",
    announcement: "No model progress for at least 2 minutes (2 agents).",
    pause: `Timeout at ${clock("2026-11-27T04:10:00.000Z")} if this continues.`,
  });
  assert.equal(rows[1]?.timing.includes("retry"), false);
  const pausedRows = providerWaitRows([slow], sessionId, now, false);
  assert.deepEqual(
    pausedRows.map(({ id }) => id),
    ["provider-1"],
  );
  assert.equal(providerWaitRows([slow], "unrelated-session", now).length, 0);
  const expired = providerWaitRows(
    [
      provider({
        slowStreams: [{ id: sessionId, agentCount: 1, pauseAt: "2026-11-27T03:59:00.000Z" }],
      }),
    ],
    sessionId,
    now,
  );
  assert.equal(expired[0]?.pause, null, "do not show a future pause time after its deadline");
});

void test("paused causes and provider waits stay independent across affected sessions", () => {
  const pauses: SessionPause[] = [
    {
      reason: "outage",
      providerId: "provider-1",
      providerName: "Local model",
      agentCount: 2,
    },
    {
      reason: "quota",
      providerId: "provider-2",
      providerName: "Hosted model",
      agentCount: 1,
    },
  ];
  assert.deepEqual(pauses.map(pauseLabel), [
    "2 agents paused: no complete reply from Local model. Retrying may incur another charge.",
    "Paused: Hosted model quota or billing limit reached. 1 agent paused.",
  ]);

  const affected = (id: string) => ({
    id,
    title: null,
    agentCount: 1,
    retrying: false,
    retryAttempt: null,
  });
  const rows = providerWaitRows(
    [
      provider({
        id: "provider-1",
        name: "Local model",
        affectedSessions: [affected(sessionId)],
      }),
      provider({
        id: "provider-2",
        name: "Hosted model",
        affectedSessions: [affected("another-session")],
      }),
      provider({
        id: "provider-3",
        name: "Other model",
        affectedSessions: [affected(sessionId)],
      }),
    ],
    sessionId,
    now,
  );
  assert.deepEqual(
    rows.map(({ id, lead }) => ({ id, lead })),
    [
      { id: "provider-1", lead: "Waiting on Local model: unavailable." },
      { id: "provider-3", lead: "Waiting on Other model: unavailable." },
    ],
  );
});

void test("retry wording reflects due and probe states without inventing a retry timer", () => {
  const affected = {
    id: sessionId,
    title: null,
    agentCount: 1,
    retrying: false,
    retryAttempt: null,
  };
  assert.equal(
    providerWaitRows(
      [provider({ queuedRetryAt: "2026-11-27T03:59:59.000Z", affectedSessions: [affected] })],
      sessionId,
      now,
    )[0]?.timing,
    "Queued (retry due).",
  );
  assert.equal(
    providerWaitRows(
      [provider({ probeEligible: true, affectedSessions: [affected] })],
      sessionId,
      now,
    )[0]?.timing,
    "Queued (waiting to probe).",
  );
  assert.equal(
    providerWaitRows(
      [provider({ state: "recovering", probeEligible: false, affectedSessions: [affected] })],
      sessionId,
      now,
    )[0]?.timing,
    "Queued.",
  );
  assert.equal(
    providerWaitRows(
      [provider({ state: "recovering", affectedSessions: [affected] })],
      sessionId,
      now,
    )[0]?.lead,
    "Waiting on Local model: recovering.",
  );
});
