import assert from "node:assert/strict";
import test from "node:test";
import { RequestError } from "../../http/RequestError.ts";
import { nextSnapshotOrder } from "../../sessions/SessionSnapshot.ts";
import type { StopReceipt } from "../../sessions/inputs/Stop.ts";
import {
  sessionId,
  firstExecutionId,
  nextExecutionId,
  snapshot,
  fixture,
  commands,
  emptyClient,
  deferred,
} from "./WorkspaceCommandsFixture.ts";

void test("a late Stop failure for an earlier execution cannot replace or block Stop for its successor", async () => {
  const workspace = fixture();
  const first = deferred<StopReceipt>();
  const second = deferred<StopReceipt>();
  const third = deferred<StopReceipt>();
  const executions: string[] = [];
  const coordinator = commands(
    workspace.access,
    emptyClient(undefined, async (_id, executionId) => {
      executions.push(executionId);
      if (executions.length === 1) return first.promise;
      if (executions.length === 2) return second.promise;
      return third.promise;
    }),
  );

  const stopFirst = coordinator.stop(
    sessionId,
    snapshot({ unsettledExecutionId: firstExecutionId }),
    undefined,
  );
  coordinator.observeSnapshot(
    snapshot({
      unsettledExecutionId: nextExecutionId,
      lastSettlement: { executionId: firstExecutionId, outcome: "completed" },
    }),
    null,
    nextSnapshotOrder(),
  );
  const stopSecond = coordinator.stop(
    sessionId,
    snapshot({ unsettledExecutionId: nextExecutionId }),
    undefined,
  );
  second.reject(new Error("acknowledgement lost"));
  await stopSecond;
  assert.equal(coordinator.status.stopping[sessionId]?.executionId, nextExecutionId);
  assert.equal(coordinator.status.stopping[sessionId]?.pending, false);

  first.reject(new Error("older acknowledgement lost"));
  await stopFirst;
  assert.equal(coordinator.status.stopping[sessionId]?.executionId, nextExecutionId);
  assert.match(coordinator.status.stopping[sessionId]?.error ?? "", /acknowledgement lost/);

  const retrySecond = coordinator.stop(
    sessionId,
    snapshot({ unsettledExecutionId: nextExecutionId }),
    undefined,
  );
  assert.deepEqual(executions, [firstExecutionId, nextExecutionId, nextExecutionId]);
  third.resolve({
    executionId: nextExecutionId,
    status: "requested",
    outcome: null,
    action: "interrupt",
    interruptId: firstExecutionId,
  });
  await retrySecond;
});

void test("interrupt Stop ignores a same-run drained snapshot started before acknowledgement", async () => {
  const workspace = fixture();
  const acknowledged = deferred<StopReceipt>();
  const coordinator = commands(
    workspace.access,
    emptyClient(undefined, () => acknowledged.promise),
  );
  const running = snapshot({ unsettledExecutionId: firstExecutionId });
  const olderRead = nextSnapshotOrder();
  const stop = coordinator.stop(sessionId, running, undefined);
  const readBeforeAcknowledgement = nextSnapshotOrder();
  acknowledged.resolve({
    executionId: firstExecutionId,
    status: "requested",
    outcome: null,
    action: "interrupt",
    interruptId: nextExecutionId,
  });
  await stop;
  assert.equal(coordinator.status.stopping[sessionId]?.pending, true);
  coordinator.observeSnapshot(
    { ...running, stopRequested: true, interruptId: nextExecutionId },
    null,
    nextSnapshotOrder(),
  );
  assert.equal(coordinator.status.stopping[sessionId]?.pending, true);
  const drained = {
    ...running,
    pauses: [
      { reason: "interrupted" as const, providerId: null, providerName: null, agentCount: 1 },
    ],
    interruptId: nextExecutionId,
  };
  coordinator.observeSnapshot({ ...drained, interruptId: firstExecutionId }, null, olderRead);
  coordinator.observeSnapshot(drained, null, readBeforeAcknowledgement);
  assert.equal(coordinator.status.stopping[sessionId]?.pending, true);
  coordinator.observeSnapshot(drained, null, nextSnapshotOrder());
  assert.equal(coordinator.status.stopping[sessionId], undefined);
});

void test("a stale Stop reports the state change and does not keep the composer pending", async () => {
  const workspace = fixture();
  const running = snapshot({ unsettledExecutionId: firstExecutionId });
  const paused = {
    ...running,
    pauses: [
      { reason: "quota" as const, providerId: "provider", providerName: "Provider", agentCount: 1 },
    ],
  };
  const saved = { ...paused, stopAction: "endPaused" as const };
  const actions: string[] = [];
  const coordinator = commands(
    workspace.access,
    emptyClient(undefined, async (_id, executionId, action) => {
      actions.push(action);
      throw new RequestError(409, { executionId, status: "stale" });
    }),
  );
  for (const observed of [running, paused, saved]) {
    await coordinator.stop(sessionId, observed, undefined);
    assert.equal(coordinator.status.stopping[sessionId]?.pending, false);
    assert.match(coordinator.status.stopping[sessionId]?.error ?? "", /run changed state/);
  }
  assert.deepEqual(actions, ["interrupt", "interrupt", "endPaused"]);
});
