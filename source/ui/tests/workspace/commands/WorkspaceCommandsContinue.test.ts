import assert from "node:assert/strict";
import test from "node:test";
import { deferred, flush } from "../../support/Deferred.ts";
import { RequestError } from "../../../src/http/RequestError.ts";
import { editDraft } from "../../../src/chat/ChatState.ts";
import type { ContinuationSubmission } from "../../../src/sessions/inputs/Continuation.ts";
import {
  continuableSnapshot,
  firstExecutionId,
  nextExecutionId,
  selection,
  sessionId,
  snapshot,
} from "../../support/fixtures/SessionSnapshots.ts";
import {
  fixture,
  commands,
  continuationReceipt,
  emptyClient,
  withVisibleDocument,
} from "./WorkspaceCommandsFixture.ts";

void test("a failed synchronous Continue journal dispatches nothing", async () => {
  const workspace = fixture();
  workspace.setWritable(false);
  let posts = 0;
  const coordinator = commands(workspace.access, {
    ...emptyClient(),
    continueSession: async () => {
      posts++;
      throw new Error("must not dispatch");
    },
  });

  await coordinator.continueSession(sessionId, continuableSnapshot(), true);

  assert.equal(posts, 0);
  assert.equal(workspace.read().chats[sessionId]?.pendingContinuation?.status, "uncertain");
  assert.equal(workspace.reload().chats[sessionId]?.pendingContinuation, null);
});

void test("Continue journals before dispatch, checks after reload, and retries the exact frozen operation", async () => {
  const workspace = fixture();
  const submissions: ContinuationSubmission[] = [];
  let journaledBeforeDispatch = false;
  const initial = commands(workspace.access, {
    ...emptyClient(),
    continueSession: async (_id, submission) => {
      submissions.push(submission);
      journaledBeforeDispatch =
        workspace.durable().chats[sessionId]?.pendingContinuation?.status === "sending";
      throw new Error("acknowledgement lost");
    },
  });

  await initial.continueSession(sessionId, continuableSnapshot({ historyRevision: 14 }), true);
  assert.equal(journaledBeforeDispatch, true);
  const firstSubmission = submissions[0]!;
  assert.deepEqual(firstSubmission, {
    operationId: firstSubmission.operationId,
    expectedHistoryRevision: 14,
    expectedLastExecutionId: firstExecutionId,
    expectedInterruptId: null,
    resumePaused: false,
    llmSelection: selection,
  });
  assert.equal(workspace.read().chats[sessionId]?.pendingContinuation?.status, "uncertain");
  assert.equal(workspace.read().chats[sessionId]?.draft, "submitted text");
  assert.equal(workspace.read().chats[sessionId]?.title, "New chat");

  workspace.reload();
  const restored = workspace.read().chats[sessionId]?.pendingContinuation;
  assert.equal(restored?.status, "uncertain");
  assert.deepEqual(restored?.original, firstSubmission);
  let posts = 0;
  const recovery = commands(workspace.access, {
    ...emptyClient(),
    continueSession: async () => {
      posts++;
      throw new Error("receipt check must not POST");
    },
    getContinuationReceipt: async () => null,
  });
  await withVisibleDocument(() => recovery.checkContinuationReceipt(sessionId));
  assert.equal(posts, 0);
  assert.equal(workspace.read().chats[sessionId]?.pendingContinuation?.status, "uncertain");

  workspace.access.updateChat(sessionId, (previous) => editDraft(previous, "draft typed later"));
  const retries: ContinuationSubmission[] = [];
  let retryJournaled = false;
  const retry = commands(workspace.access, {
    ...emptyClient(),
    continueSession: async (_id, submission) => {
      retries.push(submission);
      retryJournaled =
        workspace.durable().chats[sessionId]?.pendingContinuation?.status === "sending";
      return continuationReceipt(submission);
    },
  });
  await retry.retryOriginalContinuation(sessionId);

  assert.deepEqual(retries, [firstSubmission]);
  assert.equal(retryJournaled, true);
  assert.equal(workspace.read().chats[sessionId]?.pendingContinuation, null);
  assert.equal(workspace.read().chats[sessionId]?.knownExecutionId, firstSubmission.operationId);
  assert.equal(workspace.read().chats[sessionId]?.draft, "draft typed later");
  assert.equal(workspace.read().chats[sessionId]?.title, "New chat");
});

void test("a definite Continue conflict checks for an earlier accepted receipt before clearing its journal", async () => {
  const workspace = fixture();
  const first = commands(workspace.access, {
    ...emptyClient(),
    continueSession: async () => {
      throw new Error("acknowledgement lost");
    },
  });
  await first.continueSession(sessionId, continuableSnapshot(), true);
  const original = workspace.read().chats[sessionId]!.pendingContinuation!.original;
  const conflict = commands(workspace.access, {
    ...emptyClient(),
    continueSession: async () => {
      throw new RequestError(409, { error: "stale continuation" });
    },
    getContinuationReceipt: async () => continuationReceipt(original),
  });

  await conflict.retryOriginalContinuation(sessionId);

  assert.equal(workspace.read().chats[sessionId]?.pendingContinuation, null);
  assert.equal(workspace.read().chats[sessionId]?.knownExecutionId, original.operationId);
});

void test("a definite Continue conflict without a receipt clears uncertainty", async () => {
  const workspace = fixture();
  const coordinator = commands(workspace.access, {
    ...emptyClient(),
    continueSession: async () => {
      throw new RequestError(409, { error: "stale continuation" });
    },
    getContinuationReceipt: async () => null,
  });

  await coordinator.continueSession(sessionId, continuableSnapshot(), true);

  assert.equal(workspace.read().chats[sessionId]?.pendingContinuation, null);
  assert.match(workspace.read().chats[sessionId]?.error ?? "", /stale continuation/);
});

void test("paused Continue uses the saved execution selection and rejects a mismatched receipt", async () => {
  const workspace = fixture();
  const savedSelection = { ...selection, modelId: "paused-model" };
  const paused = continuableSnapshot({
    unsettledExecutionId: firstExecutionId,
    lastSettlement: null,
    latestLlmSelection: savedSelection,
    interruptId: nextExecutionId,
    pauses: [{ reason: "interrupted", providerId: null, providerName: null, agentCount: 0 }],
  });
  const submissions: ContinuationSubmission[] = [];
  const coordinator = commands(workspace.access, {
    ...emptyClient(),
    continueSession: async (_id, original) => {
      submissions.push(original);
      return { ...continuationReceipt(original), executionId: original.operationId };
    },
    getContinuationReceipt: async (_id, operationId) => ({
      sessionId,
      operationId,
      executionId: firstExecutionId,
    }),
  });

  await coordinator.continueSession(sessionId, paused, true, selection);

  assert.equal(submissions[0]?.expectedLastExecutionId, firstExecutionId);
  assert.equal(submissions[0]?.resumePaused, true);
  assert.equal(submissions[0]?.expectedInterruptId, nextExecutionId);
  assert.deepEqual(submissions[0]?.llmSelection, savedSelection);
  assert.equal(workspace.read().lastSelection?.modelId, selection.modelId);
  assert.equal(workspace.read().chats[sessionId]?.pendingContinuation?.status, "uncertain");
  assert.match(workspace.read().chats[sessionId]?.error ?? "", /does not match/);
  await withVisibleDocument(() => coordinator.checkContinuationReceipt(sessionId));
  assert.equal(workspace.read().chats[sessionId]?.pendingContinuation, null);
  assert.equal(workspace.read().chats[sessionId]?.knownExecutionId, firstExecutionId);
});

void test("a quota pause on this browser's own execution can journal Continue", async () => {
  const workspace = fixture();
  workspace.access.updateChat(sessionId, (chat) => ({
    ...chat,
    knownExecutionId: firstExecutionId,
  }));
  const paused = continuableSnapshot({
    unsettledExecutionId: firstExecutionId,
    lastSettlement: null,
    pauses: [
      {
        reason: "quota",
        providerId: selection.connection.id,
        providerName: "Provider",
        agentCount: 1,
      },
    ],
  });
  const coordinator = commands(workspace.access, {
    ...emptyClient(),
    continueSession: async (_id, original) => {
      assert.deepEqual(
        workspace.durable().chats[sessionId]?.pendingContinuation?.original,
        original,
      );
      assert.equal(workspace.durable().chats[sessionId]?.knownExecutionId, firstExecutionId);
      return { ...continuationReceipt(original), executionId: firstExecutionId };
    },
  });

  await coordinator.continueSession(sessionId, paused, true, selection);

  assert.equal(workspace.read().chats[sessionId]?.pendingContinuation, null);
  assert.equal(workspace.reload().chats[sessionId]?.knownExecutionId, firstExecutionId);
  assert.equal(workspace.read().chats[sessionId]?.draft, "submitted text");
});

void test("an uncertain interrupted Resume retains its checkpoint on reload without replay", async () => {
  const workspace = fixture();
  let posts = 0;
  const coordinator = commands(workspace.access, {
    ...emptyClient(),
    continueSession: async () => {
      posts++;
      throw new Error("receipt lost");
    },
  });
  await coordinator.continueSession(
    sessionId,
    snapshot({
      unsettledExecutionId: firstExecutionId,
      stopRequested: true,
      canContinue: true,
      interruptId: nextExecutionId,
    }),
    true,
  );
  assert.equal(posts, 1);
  assert.equal(
    coordinator.status.resuming[sessionId]?.operationId,
    workspace.read().chats[sessionId]?.pendingContinuation?.original.operationId,
  );
  workspace.reload();
  const pending = workspace.read().chats[sessionId]?.pendingContinuation;
  assert.equal(pending?.status, "uncertain");
  assert.equal(pending?.original.expectedInterruptId, nextExecutionId);
  assert.equal(workspace.read().chats[sessionId]?.draft, "submitted text");
  assert.equal(posts, 1);
});

const interrupted = snapshot({
  unsettledExecutionId: firstExecutionId,
  interruptId: nextExecutionId,
  canContinue: true,
});
for (const recovery of [
  "receipt",
  "retry",
  "conflict with receipt",
  "rejection",
  "pending snapshot",
]) {
  void test(`lost Resume acknowledgement: ${recovery}`, async () => {
    const workspace = fixture();
    const posts: ContinuationSubmission[] = [];
    let reads = 0;
    const accepted = (operationId: string) => ({
      sessionId,
      operationId,
      executionId: firstExecutionId,
    });
    const coordinator = commands(workspace.access, {
      ...emptyClient(),
      async continueSession(_, submission) {
        posts.push(structuredClone(submission));
        if (posts.length === 1) throw new Error("lost");
        if (recovery === "retry") return accepted(submission.operationId);
        throw new RequestError(409, { error: "stale" });
      },
      async getContinuationReceipt(_, op) {
        return recovery === "rejection" ? null : accepted(op);
      },
      async getSnapshot() {
        reads++;
        return continuableSnapshot();
      },
    });
    await coordinator.continueSession(sessionId, interrupted, true);
    const original = workspace.durable().chats[sessionId]!.pendingContinuation!.original;
    if (recovery === "receipt")
      await withVisibleDocument(() => coordinator.checkContinuationReceipt(sessionId));
    else if (recovery === "pending snapshot") {
      coordinator.observeSnapshot(
        { ...interrupted, pendingResumeOperationId: original.operationId },
        null,
      );
      assert.equal(reads, 0);
      assert.equal(coordinator.status.resuming[sessionId]?.phase, "accepted");
      coordinator.observeSnapshot(continuableSnapshot(), null);
    } else await coordinator.retryOriginalContinuation(sessionId);
    await flush();
    assert.deepEqual(
      posts,
      recovery === "receipt" || recovery === "pending snapshot" ? [original] : [original, original],
    );
    assert.equal(workspace.durable().chats[sessionId]?.pendingContinuation, null);
    if (recovery === "rejection")
      assert.match(workspace.read().chats[sessionId]?.error ?? "", /rejected/);
    assert.equal(coordinator.status.resuming[sessionId], undefined);
    assert.equal(reads, recovery === "rejection" ? 0 : 1);
  });
}

void test("foreign Resume receipts cannot accept a lost acknowledgement", async () => {
  const workspace = fixture();
  let reads = 0;
  const mismatches = [
    { sessionId: nextExecutionId },
    { operationId: firstExecutionId },
    { executionId: nextExecutionId },
  ];
  const coordinator = commands(workspace.access, {
    ...emptyClient(),
    async continueSession() {
      throw new Error("lost");
    },
    async getContinuationReceipt(_, operationId) {
      return { sessionId, operationId, executionId: firstExecutionId, ...mismatches.pop() };
    },
    async getSnapshot() {
      reads++;
      return continuableSnapshot();
    },
  });
  await coordinator.continueSession(sessionId, interrupted, true);
  const original = workspace.durable().chats[sessionId]!.pendingContinuation!.original;
  for (let i = 0; i < 3; i++) {
    await withVisibleDocument(() => coordinator.checkContinuationReceipt(sessionId));
    assert.deepEqual(workspace.durable().chats[sessionId]?.pendingContinuation?.original, original);
    assert.equal(coordinator.status.resuming[sessionId]?.phase, "admitting");
    assert.equal(reads, 0);
  }
});

void test("an accepted Resume rechecks settlement observed during a pending-generation read", async () => {
  const workspace = fixture();
  const first = deferred<ReturnType<typeof snapshot>>();
  let reads = 0;
  const coordinator = commands(workspace.access, {
    ...emptyClient(),
    async continueSession(_, original) {
      return { ...continuationReceipt(original), executionId: firstExecutionId };
    },
    async getSnapshot() {
      return ++reads === 1 ? first.promise : continuableSnapshot();
    },
  });
  await coordinator.continueSession(sessionId, interrupted, true);
  const operationId = coordinator.status.resuming[sessionId]!.operationId;
  coordinator.observeSnapshot(continuableSnapshot(), null);
  assert.equal(reads, 1);
  first.resolve({ ...interrupted, pendingResumeOperationId: operationId });
  await flush();
  assert.equal(reads, 2);
  assert.equal(coordinator.status.resuming[sessionId], undefined);
});

void test("an observed Resume supersedes its late receipt without re-admission", async () => {
  const workspace = fixture();
  const late = deferred<void>();
  let reads = 0;
  const coordinator = commands(workspace.access, {
    ...emptyClient(),
    async continueSession() {
      throw new Error("lost");
    },
    async getContinuationReceipt(_, operationId) {
      await late.promise;
      return { sessionId, operationId, executionId: firstExecutionId };
    },
    async getSnapshot() {
      reads++;
      return continuableSnapshot();
    },
  });
  await coordinator.continueSession(sessionId, interrupted, true);
  const operationId = coordinator.status.resuming[sessionId]!.operationId;
  const check = withVisibleDocument(() => coordinator.checkContinuationReceipt(sessionId));
  coordinator.observeSnapshot({ ...interrupted, activeResumeOperationId: operationId }, null);
  await flush();
  assert.equal(coordinator.status.resuming[sessionId], undefined);
  coordinator.observeSnapshot(continuableSnapshot(), null);
  late.resolve();
  await check;
  assert.equal(reads, 1);
  assert.equal(workspace.durable().chats[sessionId]?.knownExecutionId, null);
});
