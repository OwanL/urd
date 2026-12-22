import assert from "node:assert/strict";
import test from "node:test";
import { quietPhase, runActivity } from "../../../src/chat/activity/RunActivity.ts";
import type { SessionSnapshot, WorkingTimePart } from "../../../src/sessions/SessionSnapshot.ts";
import {
  firstExecutionId,
  nextExecutionId,
  sessionId,
  snapshot,
} from "../../workspace/commands/WorkspaceCommandsFixture.ts";

const startedAt = "2026-12-17T02:32:10Z";
function phase(part: WorkingTimePart | null, overrides?: Partial<SessionSnapshot>) {
  return snapshot({
    unsettledExecutionId: firstExecutionId,
    workingTime: {
      completedMilliseconds: 13_000,
      startedAt: part ? startedAt : null,
      hasUnknownDuration: false,
      breakdown: { completed: [], active: part && { ...part, startedAt } },
    },
    ...overrides,
  });
}

void test("only a draft from this execution identifies non-text model output as a tool call", () => {
  const current = phase({ category: "model", kind: "toolCallsAndData" });
  const draft = {
    session: sessionId,
    boot: "boot",
    version: 1,
    executionId: nextExecutionId,
    requestId: "request",
    callId: "call",
    entryId: "entry",
    name: "read",
    order: 0,
    state: "drafting" as const,
    argumentBytes: 40,
    head: "",
    tail: "",
  };
  const activity = () => runActivity({ snapshot: current, drafts: [draft] });
  assert.deepEqual(activity(), { label: "Receiving model response", startedAt });
  draft.executionId = firstExecutionId;
  assert.deepEqual(activity(), { label: "Drafting tool call", startedAt });
});

void test("waits describe what is blocking the run, not previously started tools", () => {
  const backgroundTools = { names: ["subagent", "subagent"], additionalCount: 0 };
  const label = (part: WorkingTimePart) =>
    runActivity({
      snapshot: phase(part, { backgroundTools, isWaitingForBackgroundTools: true }),
      drafts: [],
    })?.label;
  assert.equal(label({ category: "backgroundWait", overlap: true }), "Waiting for 2 subagents");
  assert.equal(label({ category: "model", kind: "waitingForResponse" }), "Waiting for model");
  assert.equal(label({ category: "tools", kind: "bash" }), "Running command");
  assert.equal(label({ category: "retryWait", kind: "retryDelay" }), "Waiting to retry");
});

void test("only tool data suppresses the model phase before the transcript has visible output", () => {
  for (const kind of ["generation", "toolCallsAndData", "waitingForResponse", "reasoning"]) {
    const snapshot = phase({ category: "model", kind });
    const activity = runActivity({ snapshot, drafts: [] });
    assert.ok(activity);
    const quiet = quietPhase(activity, snapshot);
    if (kind === "generation")
      assert.deepEqual(quiet, { label: "Waiting for model", startedAt, awaitingFirstBlock: true });
    else assert.equal(quiet, kind === "toolCallsAndData" ? null : activity);
  }
});

void test("a title-only wait has its own clock even when working time is paused", () => {
  const auxiliaryWait = { label: "Finishing title", startedAt };
  assert.deepEqual(
    runActivity({ snapshot: phase(null, { auxiliaryWait }), drafts: [] }),
    auxiliaryWait,
  );
});

void test("a suspended clock, user question, or stale interval is not live activity", () => {
  const active = phase({ category: "model", kind: "generation" });
  for (const snapshot of [
    phase(null),
    phase({ category: "tools", kind: "ask_user" }),
    { ...active, stopRequested: true },
    { ...active, admissionFenced: true },
    { ...active, unsettledExecutionId: null },
    { ...active, workingTime: { ...active.workingTime!, startedAt: null } },
  ])
    assert.equal(runActivity({ snapshot, drafts: [] }), null);
});
