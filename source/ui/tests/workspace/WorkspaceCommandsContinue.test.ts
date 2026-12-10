import assert from "node:assert/strict";
import test from "node:test";
import { RequestError } from "../../http/RequestError.ts";
import { editDraft } from "../../chat/ChatState.ts";
import type { ContinuationSubmission } from "../../sessions/inputs/Continuation.ts";
import {
  sessionId,
  firstExecutionId,
  nextExecutionId,
  snapshot,
  selection,
  fixture,
  commands,
  continuableSnapshot,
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
