import assert from "node:assert/strict";
import test from "node:test";
import { flush } from "../support/Deferred.ts";
import { RequestError } from "../../http/RequestError.ts";
import { nextSnapshotOrder } from "../../sessions/SessionSnapshot.ts";
import type { StartInterruptReceipt } from "../../sessions/inputs/StartOperation.ts";
import type { StopReceipt } from "../../sessions/inputs/Stop.ts";
import type { ContinuationReceipt } from "../../sessions/inputs/Continuation.ts";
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

void test("a lost or mismatched start Interrupt acknowledgement remains uncertain and retryable", async () => {
  const workspace = fixture();
  let calls = 0;
  const coordinator = commands(workspace.access, {
    ...emptyClient(),
    interruptStart: async (_id, start) => {
      calls++;
      if (calls === 1) throw new Error("connection lost");
      return {
        operationId: calls === 2 ? nextExecutionId : start.operationId,
        status: "prevented",
      };
    },
  });
  const start = { kind: "message", operationId: firstExecutionId } as const;
  for (let attempt = 0; attempt < 2; attempt++) {
    assert.equal(await coordinator.interruptStart(sessionId, start), null);
    assert.match(coordinator.status.startInterrupts[sessionId]?.error ?? "", /uncertain/i);
    assert.equal(coordinator.canInterruptStart(sessionId, start), true);
  }
  assert.equal((await coordinator.interruptStart(sessionId, start))?.status, "prevented");
  assert.equal(coordinator.canInterruptStart(sessionId, start), false);
  assert.equal(calls, 3);
});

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

const interrupted = snapshot({
  unsettledExecutionId: firstExecutionId,
  interruptId: nextExecutionId,
  pauses: [{ reason: "interrupted", providerId: null, providerName: null, agentCount: 1 }],
});

void test("a drain seen before Stop acknowledgement triggers a fresh check after it", async (t) => {
  const acknowledged = deferred<StopReceipt>();
  const fresh = deferred<ReturnType<typeof snapshot>>();
  let reads = 0;
  const coordinator = commands(fixture().access, {
    ...emptyClient(undefined, () => acknowledged.promise),
    getSnapshot: async () => {
      reads++;
      return fresh.promise;
    },
  });
  const running = snapshot({ unsettledExecutionId: firstExecutionId });
  const stop = coordinator.stop(sessionId, running, undefined);
  coordinator.observeSnapshot(interrupted, null, nextSnapshotOrder());
  assert.equal(reads, 0);
  acknowledged.resolve({
    executionId: firstExecutionId,
    status: "requested",
    outcome: null,
    action: "interrupt",
    interruptId: nextExecutionId,
  });
  await stop;
  assert.equal(coordinator.status.stopping[sessionId]?.pending, true);
  fresh.resolve(interrupted);
  assert.equal(reads, 1);
  await t.waitFor(() => assert.equal(coordinator.status.stopping[sessionId], undefined));
});

void test("a lost Interrupt checks the live checkpoint before retiring the error", async (t) => {
  let live = interrupted;
  let reads = 0;
  const coordinator = commands(fixture().access, {
    ...emptyClient(),
    async stopExecution() {
      throw new Error("lost");
    },
    async getSnapshot() {
      reads++;
      return live;
    },
  });
  await coordinator.stop(
    sessionId,
    snapshot({ unsettledExecutionId: firstExecutionId }),
    undefined,
  );
  const lost = coordinator.status.stopping[sessionId]!;
  coordinator.observeSnapshot(interrupted, null, lost.observeAfter);
  assert.equal(reads, 0);
  for (const stale of [
    { ...interrupted, stopRequested: true },
    { ...interrupted, interruptId: firstExecutionId },
    { ...interrupted, pendingResumeOperationId: nextExecutionId },
  ]) {
    live = stale;
    coordinator.observeSnapshot(interrupted, null, nextSnapshotOrder());
    await flush();
    assert.equal(coordinator.status.stopping[sessionId], lost);
  }
  live = interrupted;
  coordinator.observeSnapshot(interrupted, null, nextSnapshotOrder());
  assert.equal(reads, 4);
  await t.waitFor(() => assert.equal(coordinator.status.stopping[sessionId], undefined));
});

void test("a requested End paused waits for the target settlement", async () => {
  const client = emptyClient();
  let target: string | undefined;
  const coordinator = commands(fixture().access, {
    ...client,
    stopExecution(...args) {
      target = args[4];
      return client.stopExecution(...args);
    },
  });
  await coordinator.stop(sessionId, interrupted, undefined);
  assert.equal(target, interrupted.interruptId);
  coordinator.observeSnapshot(snapshot(), null, nextSnapshotOrder());
  assert.equal(coordinator.status.stopping[sessionId]?.pending, true);
  const settled = snapshot({
    lastSettlement: { executionId: firstExecutionId, outcome: "cancelled" },
  });
  coordinator.observeSnapshot(settled, null, nextSnapshotOrder());
  assert.equal(coordinator.canClose(sessionId, "idle"), true);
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

void test("a Resume waiting for its exact checkpoint can be interrupted locally", async () => {
  const workspace = fixture();
  const interrupt = deferred<StopReceipt>();
  const resumedIds: string[] = [];
  const coordinator = commands(workspace.access, {
    ...emptyClient(undefined, () => interrupt.promise),
    continueSession: async (_id, submission) => {
      assert.equal(submission.expectedInterruptId, nextExecutionId);
      resumedIds.push(submission.operationId);
      return { sessionId, operationId: submission.operationId, executionId: firstExecutionId };
    },
  });
  const running = snapshot({ unsettledExecutionId: firstExecutionId });
  const stop = coordinator.stop(sessionId, running, undefined);
  const cancelled = coordinator.continueSession(sessionId, running, true);
  const cancelledId = coordinator.status.resuming[sessionId]!.operationId;
  await coordinator.interruptStart(sessionId, { kind: "continuation", operationId: cancelledId });
  assert.equal(coordinator.status.resuming[sessionId], undefined);
  assert.equal(coordinator.status.startInterrupts[sessionId], undefined);
  const resumed = coordinator.continueSession(sessionId, running, true);
  const operationId = coordinator.status.resuming[sessionId]!.operationId;
  assert.notEqual(operationId, cancelledId);
  assert.deepEqual(resumedIds, []);
  interrupt.resolve({
    executionId: firstExecutionId,
    status: "requested",
    outcome: null,
    action: "interrupt",
    interruptId: nextExecutionId,
  });
  await Promise.all([stop, cancelled, resumed]);
  assert.deepEqual(resumedIds, [operationId]);
  assert.equal(workspace.read().chats[sessionId]?.draft, "submitted text");
});

void test("an old same-execution checkpoint cannot clear a newer interrupt", async () => {
  const workspace = fixture();
  const second = deferred<StartInterruptReceipt>();
  const coordinator = commands(workspace.access, {
    ...emptyClient(),
    interruptStart: async () => second.promise,
    getSnapshot: async () => snapshot({ unsettledExecutionId: firstExecutionId }),
    continueSession: async (_id, submission) => ({
      sessionId,
      operationId: submission.operationId,
      executionId: firstExecutionId,
    }),
  });
  const running = snapshot({ unsettledExecutionId: firstExecutionId });
  await coordinator.stop(sessionId, running, undefined);
  await coordinator.continueSession(sessionId, running, true);
  const operationId = coordinator.status.resuming[sessionId]!.operationId;
  const stop = coordinator.interruptStart(sessionId, { kind: "continuation", operationId });
  const checkpoint = snapshot({
    unsettledExecutionId: firstExecutionId,
    interruptId: nextExecutionId,
    pauses: [{ reason: "interrupted", providerId: null, providerName: null, agentCount: 1 }],
  });
  coordinator.observeSnapshot(checkpoint, null, nextSnapshotOrder());
  assert.equal(coordinator.status.startInterrupts[sessionId]?.pending, true);
  second.resolve({
    operationId,
    executionId: firstExecutionId,
    status: "requested",
    interruptId: "20000000-0000-0000-0000-000000000004",
  });
  await stop;
  coordinator.observeSnapshot(checkpoint, null, nextSnapshotOrder());
  assert.equal(
    coordinator.status.stopping[sessionId]?.interruptId,
    "20000000-0000-0000-0000-000000000004",
  );
});

void test("interrupting a Resume does not wait for its lost acknowledgement or block a second Resume", async () => {
  const workspace = fixture();
  const admission = deferred<ContinuationReceipt>();
  const newerAdmission = deferred<ContinuationReceipt>();
  const posted: string[] = [];
  const interrupted: string[] = [];
  const coordinator = commands(workspace.access, {
    ...emptyClient(),
    continueSession: async (_id, original) => {
      posted.push(original.operationId);
      return posted.length === 1 ? admission.promise : newerAdmission.promise;
    },
    interruptStart: async (_id, start) => {
      assert.equal(start.kind, "continuation");
      interrupted.push(start.operationId);
      return { operationId: start.operationId, status: "prevented" };
    },
  });
  const running = snapshot({ unsettledExecutionId: firstExecutionId });
  await coordinator.stop(sessionId, running, undefined);
  const first = coordinator.continueSession(sessionId, running, true);
  const operationId = coordinator.status.resuming[sessionId]!.operationId;
  await coordinator.interruptStart(sessionId, { kind: "continuation", operationId });
  assert.deepEqual(interrupted, [operationId]);
  assert.equal(workspace.read().chats[sessionId]?.pendingContinuation, null);
  const second = coordinator.continueSession(sessionId, running, true);
  const newerId = coordinator.status.resuming[sessionId]!.operationId;
  assert.notEqual(newerId, operationId);
  assert.deepEqual(posted, [operationId, newerId]);
  admission.reject(new Error("acknowledgement lost"));
  await first;
  assert.equal(
    workspace.read().chats[sessionId]?.pendingContinuation?.original.operationId,
    newerId,
  );
  assert.equal(coordinator.status.checkingContinuations[sessionId], true);
  newerAdmission.resolve({ sessionId, operationId: newerId, executionId: firstExecutionId });
  await second;
  assert.equal(workspace.read().chats[sessionId]?.pendingContinuation, null);
});

void test("same-run replacement is verified by an authoritative read, not an event alone", async () => {
  const workspace = fixture();
  const firstRead = deferred<ReturnType<typeof snapshot>>();
  const secondRead = deferred<ReturnType<typeof snapshot>>();
  let reads = 0;
  const coordinator = commands(workspace.access, {
    ...emptyClient(),
    getSnapshot: async () => (++reads === 1 ? firstRead.promise : secondRead.promise),
  });
  const running = snapshot({ unsettledExecutionId: firstExecutionId });
  await coordinator.stop(sessionId, running, undefined);
  const replaced = { ...running, interruptId: null, stopAction: "interrupt" as const };
  coordinator.observeSnapshot(replaced, null, nextSnapshotOrder());
  assert.equal(coordinator.status.stopping[sessionId]?.pending, true);
  firstRead.resolve({ ...running, stopRequested: true, interruptId: nextExecutionId });
  await flush();
  assert.equal(coordinator.status.stopping[sessionId]?.pending, true);
  coordinator.observeSnapshot(replaced, null, nextSnapshotOrder());
  secondRead.resolve({
    ...running,
    stopRequested: true,
    interruptId: "20000000-0000-0000-0000-000000000004",
  });
  await flush();
  assert.equal(coordinator.status.stopping[sessionId], undefined);
});

void test("Stop fences an active resumed generation even when the execution ID is unchanged", async () => {
  const workspace = fixture();
  const targets: Array<string | undefined> = [];
  const coordinator = commands(
    workspace.access,
    emptyClient(undefined, async (_id, executionId, action, target) => {
      targets.push(target);
      return {
        executionId,
        status: "requested",
        outcome: null,
        action,
        interruptId: nextExecutionId,
      };
    }),
  );
  await coordinator.stop(
    sessionId,
    snapshot({ unsettledExecutionId: firstExecutionId, activeResumeOperationId: nextExecutionId }),
    undefined,
  );
  assert.deepEqual(targets, [nextExecutionId]);
});

void test("a Resume remains locally fenced until its active generation is confirmed", async () => {
  const workspace = fixture();
  const firstRead = deferred<ReturnType<typeof snapshot>>();
  const secondRead = deferred<ReturnType<typeof snapshot>>();
  let reads = 0;
  const coordinator = commands(workspace.access, {
    ...emptyClient(),
    continueSession: async (_id, submission) => ({
      sessionId,
      operationId: submission.operationId,
      executionId: firstExecutionId,
    }),
    getSnapshot: async () => (++reads === 1 ? firstRead.promise : secondRead.promise),
  });
  const running = snapshot({ unsettledExecutionId: firstExecutionId });
  await coordinator.stop(sessionId, running, undefined);
  await coordinator.continueSession(sessionId, running, true);
  const operationId = coordinator.status.resuming[sessionId]!.operationId;
  firstRead.resolve({
    ...running,
    pendingResumeOperationId: operationId,
    activeResumeOperationId: nextExecutionId,
  });
  await flush();
  assert.equal(coordinator.status.resuming[sessionId]?.operationId, operationId);
  coordinator.observeSnapshot(running, null, nextSnapshotOrder());
  secondRead.resolve({ ...running, activeResumeOperationId: operationId });
  await flush();
  assert.equal(coordinator.status.resuming[sessionId], undefined);
});

for (const replacement of ["newer-generation", "settled", "successor"] as const) {
  void test(`a fresh ${replacement} clears an accepted local Resume and its old interrupt`, async () => {
    const workspace = fixture();
    const read = deferred<ReturnType<typeof snapshot>>();
    const coordinator = commands(workspace.access, {
      ...emptyClient(),
      continueSession: async (_id, submission) => ({
        sessionId,
        operationId: submission.operationId,
        executionId: firstExecutionId,
      }),
      getSnapshot: async () => read.promise,
    });
    const running = snapshot({ unsettledExecutionId: firstExecutionId });
    await coordinator.stop(sessionId, running, undefined);
    await coordinator.continueSession(sessionId, running, true);
    assert.ok(coordinator.status.resuming[sessionId]);
    read.resolve(
      replacement === "newer-generation"
        ? { ...running, activeResumeOperationId: nextExecutionId }
        : snapshot({
            unsettledExecutionId: replacement === "successor" ? nextExecutionId : null,
            lastSettlement: { executionId: firstExecutionId, outcome: "completed" },
          }),
    );
    await flush();
    assert.equal(coordinator.status.resuming[sessionId], undefined);
    assert.equal(coordinator.status.stopping[sessionId], undefined);
  });
}

void test("a lost Stop releases Close only after exact settlement past its fence", async () => {
  const workspace = fixture();
  const coordinator = commands(workspace.access, {
    ...emptyClient(),
    async stopExecution() {
      throw new Error("lost");
    },
  });
  await coordinator.stop(
    sessionId,
    snapshot({ unsettledExecutionId: firstExecutionId }),
    undefined,
  );
  const lost = coordinator.status.stopping[sessionId]!;
  assert.equal(lost.pending, false);
  const settled = snapshot({
    lastSettlement: { executionId: firstExecutionId, outcome: "completed" },
  });
  coordinator.observeSnapshot(settled, null, lost.observeAfter);
  coordinator.observeSnapshot(snapshot(), null, nextSnapshotOrder());
  coordinator.observeSnapshot(
    snapshot({ lastSettlement: { executionId: nextExecutionId, outcome: "completed" } }),
    null,
    nextSnapshotOrder(),
  );
  assert.equal(coordinator.status.stopping[sessionId], lost);
  assert.equal(coordinator.canClose(sessionId, "idle"), false);
  coordinator.observeSnapshot(settled, null, nextSnapshotOrder());
  assert.equal(coordinator.canClose(sessionId, "idle"), true);
});
