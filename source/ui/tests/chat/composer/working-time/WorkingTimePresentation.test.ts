import assert from "node:assert/strict";
import test from "node:test";
import type { SessionWorkingTime } from "../../../../src/sessions/SessionSnapshot.ts";
import {
  formatWorkingTimeDetail,
  formatWorkingTimeRow,
  workingTimeGroups,
} from "../../../../src/chat/composer/working-time/WorkingTimePresentation.ts";

void test("categorizes known durations once, with only reported phases and overlap identified separately", () => {
  const startedAt = "2026-11-12T12:00:00Z";
  const time: SessionWorkingTime = {
    completedMilliseconds: 126_000,
    startedAt,
    hasUnknownDuration: true,
    breakdown: {
      completed: [
        { category: "model", kind: "waitingForResponse", milliseconds: 25_000 },
        { category: "model", milliseconds: 6_000 },
        { category: "tools", kind: "bash", milliseconds: 61_000 },
        { category: "tools", kind: "bash", milliseconds: 15_000 },
        { category: "tools", overlap: true, milliseconds: 10_000 },
        { category: "backgroundWait", kind: "browser", milliseconds: 5_000 },
        { category: "retryWait", kind: "probeInFlight", milliseconds: 4_000 },
        { category: "other", milliseconds: 0 },
      ],
      active: { category: "model", kind: "generation", startedAt },
    },
  };
  const live = workingTimeGroups(time, 130_000, true);
  assert.deepEqual(
    live.map(({ label, milliseconds }) => [label, milliseconds]),
    [
      ["Model", 35_000],
      ["Tools", 86_000],
      ["Background wait", 5_000],
      ["Retry wait", 4_000],
    ],
  );
  const labels = (key: string) =>
    live.find((group) => group.key === key)?.parts.map(({ label }) => label);
  assert.deepEqual(labels("model"), [
    "Waiting for response",
    "Response generation",
    "Phase not recorded",
  ]);
  assert.deepEqual(labels("tools"), ["Bash", "Overlapping tools"]);
  assert.deepEqual(labels("backgroundWait"), ["Browser"]);
  assert.deepEqual(labels("retryWait"), ["Checking provider availability"]);
  assert.match(live[1]!.note!, /count once/);
  const fenced = workingTimeGroups(time, time.completedMilliseconds, false);
  assert.equal(fenced[0]?.milliseconds, 31_000);
  assert.deepEqual(
    fenced[0]?.parts.map(({ label }) => label),
    ["Waiting for response", "Phase not recorded"],
  );
});

void test("unrecorded attribution stays visible; zero doesn't acquire a category", () => {
  const time = { completedMilliseconds: 61_000, startedAt: null, hasUnknownDuration: true };
  const groups = workingTimeGroups(time, 61_000, false);
  assert.deepEqual(
    groups.map(({ label, milliseconds, parts }) => ({ label, milliseconds, parts })),
    [{ label: "Breakdown unavailable", milliseconds: 61_000, parts: [] }],
  );
  assert.deepEqual(workingTimeGroups({ ...time, completedMilliseconds: 0 }, 0, false), []);
  assert.equal(formatWorkingTimeRow(59_999), "<1m");
  assert.equal(formatWorkingTimeDetail(123_000), "2m 3s");
  assert.equal(formatWorkingTimeDetail(999), "<1s");
});
