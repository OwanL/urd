import assert from "node:assert/strict";
import test from "node:test";
import { RequestError } from "../../http/RequestError.ts";
import { nextSnapshotOrder } from "../../sessions/SessionSnapshot.ts";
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

void test("Resume waits for the exact interrupt receipt; re-interrupt waits for Resume admission", async () => {
  const workspace = fixture();
  const interrupt = deferred<StopReceipt>();
  const continuation = deferred<ContinuationReceipt>();
  const stopTargets: Array<string | undefined> = [];
  let resumedId = "";
  const coordinator = commands(workspace.access, {
    ...emptyClient(),
    stopExecution: async (_id, executionId, action, resumeId) => {
      stopTargets.push(resumeId);
      if (stopTargets.length === 1) return interrupt.promise;
      return {
        executionId,
        status: "requested",
        outcome: null,
        action,
        interruptId: nextExecutionId,
      };
    },
    continueSession: async (_id, submission) => {
      assert.equal(submission.expectedInterruptId, nextExecutionId);
      resumedId = submission.operationId;
      return continuation.promise;
    },
  });
  const running = snapshot({ unsettledExecutionId: firstExecutionId });
  const first = coordinator.stop(sessionId, running, undefined);
  const resume = coordinator.continueSession(sessionId, running, true);
  const operationId = coordinator.status.resuming[sessionId]!.operationId;
  const second = coordinator.stop(sessionId, running, undefined);
  assert.deepEqual(stopTargets, [undefined]);
  assert.equal(resumedId, "");
  interrupt.resolve({
    executionId: firstExecutionId,
    status: "requested",
    outcome: null,
    action: "interrupt",
    interruptId: nextExecutionId,
  });
  await first;
  await new Promise<void>((resolve) => setImmediate(resolve));
  assert.equal(resumedId, operationId);
  assert.deepEqual(stopTargets, [undefined]);
  continuation.resolve({ sessionId, operationId, executionId: firstExecutionId });
  await Promise.all([resume, second]);
  assert.deepEqual(stopTargets, [undefined, operationId]);
  assert.equal(workspace.read().chats[sessionId]?.draft, "submitted text");
});

void test("an old same-execution checkpoint cannot clear a newer interrupt", async () => {
  const workspace = fixture();
  const second = deferred<StopReceipt>();
  let count = 0;
  const coordinator = commands(workspace.access, {
    ...emptyClient(),
    stopExecution: async (_id, executionId, action) => {
      if (++count === 2) return second.promise;
      return {
        executionId,
        status: "requested",
        outcome: null,
        action,
        interruptId: nextExecutionId,
      };
    },
    continueSession: async (_id, submission) => ({
      sessionId,
      operationId: submission.operationId,
      executionId: firstExecutionId,
    }),
  });
  const running = snapshot({ unsettledExecutionId: firstExecutionId });
  await coordinator.stop(sessionId, running, undefined);
  await coordinator.continueSession(sessionId, running, true);
  const stop = coordinator.stop(sessionId, running, undefined);
  const checkpoint = snapshot({
    unsettledExecutionId: firstExecutionId,
    interruptId: nextExecutionId,
    pauses: [{ reason: "interrupted", providerId: null, providerName: null, agentCount: 1 }],
  });
  coordinator.observeSnapshot(checkpoint, null, nextSnapshotOrder());
  assert.equal(coordinator.status.stopping[sessionId]?.pending, true);
  second.resolve({
    executionId: firstExecutionId,
    status: "requested",
    outcome: null,
    action: "interrupt",
    interruptId: "20000000-0000-0000-0000-000000000004",
  });
  await stop;
  coordinator.observeSnapshot(checkpoint, null, nextSnapshotOrder());
  assert.equal(
    coordinator.status.stopping[sessionId]?.interruptId,
    "20000000-0000-0000-0000-000000000004",
  );
});

void test("re-interrupt uses the exact Resume identity even when its acknowledgement is lost", async () => {
  const workspace = fixture();
  const admission = deferred<ContinuationReceipt>();
  const targets: Array<string | undefined> = [];
  const coordinator = commands(workspace.access, {
    ...emptyClient(),
    stopExecution: async (_id, executionId, action, target) => {
      targets.push(target);
      return {
        executionId,
        status: "requested",
        outcome: null,
        action,
        interruptId: nextExecutionId,
      };
    },
    continueSession: async () => admission.promise,
  });
  const running = snapshot({ unsettledExecutionId: firstExecutionId });
  await coordinator.stop(sessionId, running, undefined);
  const resume = coordinator.continueSession(sessionId, running, true);
  const operationId = coordinator.status.resuming[sessionId]!.operationId;
  const stop = coordinator.stop(sessionId, running, undefined);
  admission.reject(new Error("acknowledgement lost"));
  await Promise.all([resume, stop]);
  assert.deepEqual(targets, [undefined, operationId]);
  assert.equal(workspace.read().chats[sessionId]?.pendingContinuation?.status, "uncertain");
  workspace.reload();
  assert.equal(
    workspace.read().chats[sessionId]?.pendingContinuation?.original.operationId,
    operationId,
  );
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
  await new Promise<void>((resolve) => setImmediate(resolve));
  assert.equal(coordinator.status.stopping[sessionId]?.pending, true);
  coordinator.observeSnapshot(replaced, null, nextSnapshotOrder());
  secondRead.resolve({
    ...running,
    stopRequested: true,
    interruptId: "20000000-0000-0000-0000-000000000004",
  });
  await new Promise<void>((resolve) => setImmediate(resolve));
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
  await new Promise<void>((resolve) => setImmediate(resolve));
  assert.equal(coordinator.status.resuming[sessionId]?.operationId, operationId);
  coordinator.observeSnapshot(running, null, nextSnapshotOrder());
  secondRead.resolve({ ...running, activeResumeOperationId: operationId });
  await new Promise<void>((resolve) => setImmediate(resolve));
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
    await new Promise<void>((resolve) => setImmediate(resolve));
    assert.equal(coordinator.status.resuming[sessionId], undefined);
    assert.equal(coordinator.status.stopping[sessionId], undefined);
  });
}
