import assert from "node:assert/strict";
import { test } from "node:test";
import { deferred, flush } from "../../support/Deferred.ts";
import { stubPageEvents } from "../../support/PageEvents.ts";
import { RequestError } from "../../../src/http/RequestError.ts";
import { appendDraftImage, capturePromptDraft, editDraft } from "../../../src/chat/ChatState.ts";
import { maxUserImages } from "../../../src/chat/user-images/ImagePaste.ts";
import type { QueueResumeReceipt } from "../../../src/sessions/inputs/StartOperation.ts";
import { nextSnapshotOrder } from "../../../src/sessions/SessionSnapshot.ts";
import type { UserMessageSubmission } from "../../../src/sessions/inputs/UserMessageSubmission.ts";
import {
  firstExecutionId,
  selection,
  sessionId,
  snapshot,
} from "../../support/fixtures/SessionSnapshots.ts";
import {
  commands,
  receipt,
  emptyClient,
  fixture,
  withVisibleDocument,
} from "./WorkspaceCommandsFixture.ts";

void test("queues during Stop drain and leaves newer draft text alone", async () => {
  const workspace = fixture();
  const finish = deferred<void>();
  const coordinator = commands(workspace.access, {
    ...emptyClient(),
    async enqueuePrompt(id, submission) {
      assert.equal(id, sessionId);
      assert.equal(submission.text, "submitted text");
      assert.deepEqual(workspace.durable().chats[id]?.pendingPrompt?.original, submission);
      await finish.promise;
      return { sessionId: id, submission, status: "queued" };
    },
  });
  const draining = snapshot({
    unsettledExecutionId: firstExecutionId,
    admissionFenced: true,
    stopRequested: true,
  });
  const sent = coordinator.enqueuePrompt(sessionId, draining, selection);
  workspace.access.updateChat(sessionId, (chat) => editDraft(chat, "follow-up draft"));
  finish.resolve();
  assert.equal((await sent)?.status, "queued");
  assert.equal(workspace.read().chats[sessionId]?.pendingPrompt, undefined);
  assert.equal(workspace.read().chats[sessionId]?.draft, "follow-up draft");
});

void test("an idle existing chat journals its prompt before using the queue endpoint", async () => {
  const workspace = fixture();
  const selected = { ...selection, modelId: "idle-queue-model" };
  workspace.access.updateChat(sessionId, (chat) => ({ ...chat, selection: null }));
  let posts = 0;
  let sends = 0;
  let journaledId: string | null = null;
  const coordinator = commands(workspace.access, {
    ...emptyClient(async () => {
      sends++;
      throw new Error("Existing chats must queue, not use direct Send.");
    }),
    async enqueuePrompt(id, submission) {
      posts++;
      assert.equal(id, sessionId);
      const saved = workspace.durable().chats[id]!;
      assert.deepEqual(saved.pendingPrompt?.original, submission);
      assert.equal(saved.pendingPrompt?.status, "sending");
      assert.deepEqual(saved.queueStart, { kind: "queue", operationId: submission.submissionId });
      assert.equal(journaledId, submission.submissionId);
      assert.equal(submission.expectedHistoryRevision, 7);
      assert.deepEqual(submission.llmSelection, selected);
      return { sessionId: id, submission, status: "queued" };
    },
  });
  const receipt = await coordinator.enqueuePrompt(
    sessionId,
    snapshot({ latestLlmSelection: null }),
    selected,
    (id) => {
      journaledId = id;
    },
  );
  assert.equal(receipt?.status, "queued");
  assert.equal(posts, 1);
  assert.equal(sends, 0);
  assert.deepEqual(workspace.durable().lastSelection, selected);
  assert.equal(workspace.read().chats[sessionId]?.selection, null);
  assert.equal(workspace.read().chats[sessionId]?.pendingPrompt, undefined);
  assert.equal(workspace.read().chats[sessionId]?.queueStart?.operationId, journaledId);
  assert.equal(workspace.read().chats[sessionId]?.draft, "");
});

void test("captured uploads preserve image order and the selected model after selection changes", async () => {
  const workspace = fixture();
  const uploadedImageId = "30000000-0000-0000-0000-000000000001";
  const uploadingImageId = "30000000-0000-0000-0000-000000000002";
  const newerImageId = "30000000-0000-0000-0000-000000000003";
  const selectedAtSend = { ...selection, modelId: "image-model", supportsImages: true };
  const changedSelection = { ...selection, modelId: "text-only-model", supportsImages: false };
  workspace.access.updateChat(sessionId, (chat) =>
    appendDraftImage(
      { ...chat, selection: selectedAtSend },
      { imageId: uploadedImageId, width: 4, height: 4 },
    ),
  );
  const captured = capturePromptDraft(workspace.read().chats[sessionId]!, [uploadingImageId]);
  workspace.access.updateChat(sessionId, (chat) => {
    const uploaded = appendDraftImage(chat, { imageId: uploadingImageId, width: 4, height: 4 });
    const next = { ...editDraft(uploaded, "newer text"), selection: changedSelection };
    return appendDraftImage(next, { imageId: newerImageId, width: 4, height: 4 });
  });
  const coordinator = commands(workspace.access, {
    ...emptyClient(),
    async enqueuePrompt(id, submission) {
      assert.equal(submission.text, "submitted text");
      assert.deepEqual(submission.imageIds, [uploadedImageId, uploadingImageId]);
      assert.deepEqual(submission.llmSelection, selectedAtSend);
      assert.deepEqual(workspace.durable().chats[id]?.pendingPrompt?.original, submission);
      return { sessionId: id, submission, status: "queued" };
    },
  });
  const receipt = await coordinator.enqueuePrompt(
    sessionId,
    snapshot(),
    selectedAtSend,
    undefined,
    captured,
  );
  assert.equal(receipt?.status, "queued");
  assert.equal(workspace.read().chats[sessionId]?.draft, "newer text");
  assert.deepEqual(
    workspace.read().chats[sessionId]?.draftImages.map((image) => image.imageId),
    [uploadedImageId, uploadingImageId, newerImageId],
  );
});

for (const { name, count, supportsImages, accepted } of [
  { name: "the maximum image count", count: maxUserImages, supportsImages: true, accepted: true },
  {
    name: "a ninth image still uploading",
    count: maxUserImages + 1,
    supportsImages: true,
    accepted: false,
  },
  { name: "a text-only model", count: 1, supportsImages: false, accepted: false },
]) {
  void test(`the prompt queue handles ${name} before journaling`, async () => {
    const workspace = fixture();
    const selected = { ...selection, supportsImages };
    const images = Array.from({ length: Math.min(count, maxUserImages) }, (_, index) => ({
      imageId: `30000000-0000-0000-0000-${String(index + 1).padStart(12, "0")}`,
      width: 4,
      height: 4,
    }));
    workspace.access.updateChat(sessionId, (chat) => ({
      ...chat,
      selection: selected,
      draftImages: images,
    }));
    const uploading = count > maxUserImages ? ["30000000-0000-0000-0000-000000000099"] : [];
    const draft = capturePromptDraft(workspace.read().chats[sessionId]!, uploading);
    let journaled = false;
    let posts = 0;
    const coordinator = commands(workspace.access, {
      ...emptyClient(),
      async enqueuePrompt(id, submission) {
        posts++;
        return { sessionId: id, submission, status: "queued" };
      },
    });
    const queued = await coordinator.enqueuePrompt(
      sessionId,
      snapshot(),
      selected,
      () => {
        journaled = true;
      },
      draft,
    );
    assert.equal(journaled, accepted);
    assert.equal(posts, accepted ? 1 : 0);
    assert.equal(queued?.status === "queued", accepted);
    assert.equal(workspace.read().chats[sessionId]?.pendingPrompt, undefined);
    if (!accepted) assert.deepEqual(workspace.read().chats[sessionId]?.draftImages, images);
  });
}

void test("a failed queue journal retains the draft and never dispatches", async () => {
  const workspace = fixture();
  const image = { imageId: "retained", width: 4, height: 4 };
  workspace.access.updateChat(sessionId, (chat) => appendDraftImage(chat, image));
  workspace.setWritable(false);
  let queuePosts = 0;
  let directSends = 0;
  let journaled = false;
  const coordinator = commands(workspace.access, {
    ...emptyClient(async () => {
      directSends++;
      throw new Error("must not dispatch");
    }),
    async enqueuePrompt() {
      queuePosts++;
      throw new Error("must not dispatch");
    },
  });

  await coordinator.enqueuePrompt(
    sessionId,
    snapshot(),
    { ...selection, supportsImages: true },
    () => {
      journaled = true;
    },
  );

  const chat = workspace.read().chats[sessionId]!;
  assert.equal(queuePosts, 0);
  assert.equal(directSends, 0);
  assert.equal(journaled, false);
  assert.equal(chat.pendingPrompt, undefined);
  assert.equal(chat.queueStart, undefined);
  assert.equal(chat.draft, "submitted text");
  assert.match(chat.promptQueueError ?? "", /journal could not be saved/);
  assert.deepEqual(chat.draftImages, [image]);
  const restored = workspace.reload().chats[sessionId]!;
  assert.equal(restored.pendingPrompt, undefined);
  assert.equal(restored.queueStart, undefined);
  assert.deepEqual(restored.draftImages, [image]);
});

void test("a first 400 refusal clears the queue attempt and cannot be retried as uncertain", async () => {
  const workspace = fixture();
  let posts = 0;
  const coordinator = commands(workspace.access, {
    ...emptyClient(),
    async enqueuePrompt() {
      posts++;
      throw new RequestError(400, { error: "The queue refused this prompt." });
    },
  });

  assert.equal(await coordinator.enqueuePrompt(sessionId, snapshot(), selection), null);
  const refused = workspace.read().chats[sessionId]!;
  assert.equal(posts, 1);
  assert.equal(refused.pendingPrompt, undefined);
  assert.equal(refused.queueStart, undefined);
  assert.equal(refused.draft, "submitted text");
  assert.match(refused.promptQueueError ?? "", /Message not queued/);
  assert.equal(await coordinator.retryEnqueuePrompt(sessionId), null);
  assert.equal(posts, 1);
});

void test("a 400 on queue retry cannot rule out an earlier admission", async () => {
  const workspace = fixture();
  const posts: UserMessageSubmission[] = [];
  const coordinator = commands(workspace.access, {
    ...emptyClient(),
    async enqueuePrompt(_id, submission) {
      posts.push(submission);
      throw new RequestError(posts.length === 1 ? 500 : 400, null);
    },
  });
  await coordinator.enqueuePrompt(sessionId, snapshot(), selection);
  await coordinator.retryEnqueuePrompt(sessionId);
  assert.equal(posts.length, 2);
  assert.deepEqual(posts[1], posts[0]);
  const pending = workspace.reload().chats[sessionId]?.pendingPrompt;
  assert.equal(pending?.status, "uncertain");
  assert.deepEqual(pending?.original, posts[0]);
});

void test("returning to a tab can recheck an aborted queue read without replaying the prompt", async (t) => {
  stubPageEvents(t);
  const workspace = fixture();
  const stale = deferred<null>();
  const fresh = deferred<null>();
  const reads: (AbortSignal | undefined)[] = [];
  let posts = 0;
  const coordinator = commands(workspace.access, {
    ...emptyClient(),
    async enqueuePrompt() {
      posts++;
      throw new Error("lost reply");
    },
    getPromptQueueReceipt(_id, _submission, signal) {
      reads.push(signal);
      return reads.length === 1 ? stale.promise : fresh.promise;
    },
  });
  await coordinator.enqueuePrompt(sessionId, snapshot(), selection);
  const stopWatching = coordinator.watchPendingReceipts();
  assert.ok(coordinator.forChat(sessionId).checkingPrompt);
  const visibility = (hidden: boolean) => {
    Object.assign(document, { hidden });
    document.dispatchEvent(new Event("visibilitychange"));
  };
  visibility(true);
  assert.ok(reads[0]?.aborted);
  assert.equal(coordinator.forChat(sessionId).checkingPrompt, false);
  visibility(false);
  assert.equal(reads.length, 2);
  stale.resolve(null);
  await flush();
  window.dispatchEvent(new Event("focus"));
  await coordinator.retryEnqueuePrompt(sessionId);
  assert.equal(reads.length, 2);
  assert.equal(posts, 1);
  fresh.resolve(null);
  await flush();
  stopWatching();
  assert.equal(coordinator.forChat(sessionId).checkingPrompt, false);
  assert.equal(workspace.read().chats[sessionId]?.pendingPrompt?.status, "uncertain");
});

for (const saved of [true, false]) {
  void test(`after a 500, reload checks the ${saved ? "saved" : "missing"} prompt receipt before Retry`, async () => {
    const workspace = fixture();
    const posts: UserMessageSubmission[] = [];
    const reads: string[][] = [];
    const client = {
      ...emptyClient(),
      async enqueuePrompt(id: string, submission: UserMessageSubmission) {
        posts.push(submission);
        if (posts.length === 1) throw new RequestError(500, null);
        return { sessionId: id, submission, status: "dispatched" as const };
      },
      async getPromptQueueReceipt(id: string, submissionId: string) {
        reads.push([id, submissionId]);
        return saved ? { sessionId: id, submission: posts[0]!, status: "queued" as const } : null;
      },
    };
    const coordinator = commands(workspace.access, client);
    assert.equal(await coordinator.enqueuePrompt(sessionId, snapshot(), selection), null);
    assert.equal(workspace.reload().chats[sessionId]?.pendingPrompt?.status, "uncertain");
    const restored = commands(workspace.access, client);
    await withVisibleDocument(() => restored.checkPromptQueueReceipt(sessionId));
    assert.deepEqual(reads, [[sessionId, posts[0]!.submissionId]]);
    assert.equal(posts.length, 1);
    if (!saved) {
      assert.equal(workspace.read().chats[sessionId]?.pendingPrompt?.status, "uncertain");
      const retry = await restored.retryEnqueuePrompt(sessionId);
      assert.equal(retry?.status, "dispatched");
      assert.equal(posts.length, 2);
      assert.deepEqual(posts[0], posts[1]);
    }
    assert.equal(workspace.reload().chats[sessionId]?.pendingPrompt, undefined);
    assert.equal(workspace.read().chats[sessionId]?.draft, "");
  });
}

for (const acknowledged of [false, true]) {
  void test(`interrupting an idle queue start holds the exact prompt ${acknowledged ? "after" : "before"} its receipt across reload`, async () => {
    const workspace = fixture();
    const posted = deferred<UserMessageSubmission>();
    const finish = deferred<void>();
    const checkpoint = "30000000-0000-0000-0000-000000000003";
    const client: ReturnType<typeof emptyClient> = {
      ...emptyClient(),
      async enqueuePrompt(id, submission) {
        posted.resolve(submission);
        await finish.promise;
        return { sessionId: id, submission, status: "queued" };
      },
      async interruptStart(id, operation) {
        assert.equal(id, sessionId);
        assert.deepEqual(operation, {
          kind: "queue",
          operationId: (await posted.promise).submissionId,
        });
        return { operationId: operation.operationId, status: "requested", interruptId: checkpoint };
      },
    };
    const coordinator = commands(workspace.access, client);
    const send = coordinator.enqueuePrompt(sessionId, snapshot(), selection);
    try {
      const submission = await posted.promise;
      workspace.access.updateChat(sessionId, (chat) => editDraft(chat, "newer draft"));
      if (acknowledged) {
        finish.resolve();
        await send;
        assert.equal(workspace.read().chats[sessionId]?.pendingPrompt, undefined);
      }
      const start = workspace.reload().chats[sessionId]?.queueStart;
      const reloaded = commands(workspace.access, client);
      assert.ok(start);
      assert.equal(start.operationId, submission.submissionId);
      await reloaded.interruptStart(sessionId, {
        kind: start.kind,
        operationId: start.operationId,
      });
      assert.equal(reloaded.status.queueHolds[sessionId]?.interruptId, checkpoint);
      assert.equal(workspace.read().chats[sessionId]?.queueStart, undefined);
    } finally {
      finish.resolve();
      assert.equal((await send)?.status, "queued");
    }
    assert.equal(workspace.read().chats[sessionId]?.draft, "newer draft");
  });
}

void test("a disconnected queue Resume survives reload and interrupt does not wait for its original acknowledgement", async () => {
  const workspace = fixture();
  const oldReply = deferred<QueueResumeReceipt>();
  const releases: string[] = [];
  let releaseStillActive = true;
  const hold = "30000000-0000-0000-0000-000000000003";
  const client: ReturnType<typeof emptyClient> = {
    ...emptyClient(),
    async getSnapshot() {
      return snapshot({
        promptQueueResumeOperationId: releaseStillActive ? (releases[1] ?? null) : null,
      });
    },
    async resumePromptQueue(id, interruptId, operationId) {
      assert.equal(id, sessionId);
      assert.equal(interruptId, hold);
      releases.push(operationId);
      return releases.length === 1
        ? oldReply.promise
        : { operationId, interruptId, status: "released" };
    },
    async interruptStart(id, start) {
      assert.equal(id, sessionId);
      assert.deepEqual(start, { kind: "queueResume", operationId: releases[0] });
      return { operationId: start.operationId, status: "prevented" };
    },
  };
  const coordinator = commands(workspace.access, client);
  const old = coordinator.resumePromptQueue(sessionId, hold);
  coordinator.observeSnapshot(snapshot(), null, nextSnapshotOrder());
  workspace.access.updateChat(sessionId, (chat) => editDraft(chat, "newer draft"));
  assert.equal(workspace.reload().chats[sessionId]?.queueStart?.operationId, releases[0]);
  const reloaded = commands(workspace.access, client);
  await reloaded.interruptStart(sessionId, { kind: "queueResume", operationId: releases[0]! });
  await reloaded.resumePromptQueue(sessionId, hold);
  assert.equal(releases.length, 2);
  assert.notEqual(releases[1], releases[0]);
  oldReply.reject(new Error("Lost Resume acknowledgement"));
  await old;
  const operationId = releases[1]!;
  reloaded.observeSnapshot(
    snapshot({ promptQueueResumeOperationId: operationId }),
    null,
    nextSnapshotOrder(),
  );
  assert.equal(workspace.read().chats[sessionId]?.queueStart?.operationId, operationId);
  reloaded.observeSnapshot(snapshot(), null, nextSnapshotOrder());
  await flush();
  assert.equal(workspace.read().chats[sessionId]?.queueStart?.operationId, operationId);
  releaseStillActive = false;
  reloaded.observeSnapshot(snapshot(), null, nextSnapshotOrder());
  await flush();
  assert.equal(workspace.read().chats[sessionId]?.queueStart, undefined);
  assert.equal(workspace.read().chats[sessionId]?.draft, "newer draft");
});

void test("after reload a lost empty queue Resume acknowledgement is reconciled without replay", async () => {
  const workspace = fixture();
  const response = deferred<QueueResumeReceipt>();
  const checked = deferred<void>();
  const hold = "30000000-0000-0000-0000-000000000003";
  let operationId: string | undefined;
  let receipt: QueueResumeReceipt | null = null;
  let snapshots = 0;
  const client: ReturnType<typeof emptyClient> = {
    ...emptyClient(),
    async resumePromptQueue(_id, interruptId, started) {
      assert.equal(interruptId, hold);
      assert.equal(operationId, undefined, "reconciliation must not replay Resume");
      operationId = started;
      return response.promise;
    },
    async getPromptQueueResumeReceipt(id, operation, signal) {
      assert.equal(id, sessionId);
      assert.equal(operation, operationId);
      assert.ok(signal);
      return receipt;
    },
    async getSnapshot(id, signal) {
      assert.equal(id, sessionId);
      assert.ok(signal);
      snapshots++;
      checked.resolve();
      return snapshot();
    },
  };
  const original = commands(workspace.access, client).resumePromptQueue(sessionId, hold);
  assert.ok(operationId);
  try {
    // This snapshot could just predate delivery. A missing receipt must not drop Stop.
    assert.equal(workspace.reload().chats[sessionId]?.queueStart?.operationId, operationId);
    const reloaded = commands(workspace.access, client);
    reloaded.observeSnapshot(snapshot(), null, nextSnapshotOrder());
    await flush();
    assert.equal(workspace.read().chats[sessionId]?.queueStart?.operationId, operationId);
    assert.equal(snapshots, 0);

    receipt = { operationId, interruptId: hold, status: "released" };
    reloaded.observeSnapshot(snapshot(), null, nextSnapshotOrder());
    await checked.promise;
    await flush();
    assert.equal(workspace.reload().chats[sessionId]?.queueStart, undefined);
    assert.equal(snapshots, 1);
  } finally {
    response.reject(new Error("Acknowledgement lost"));
    await original;
  }
});

void test("a queue Resume is not posted if its exact journal could not be saved", async () => {
  const workspace = fixture();
  workspace.setWritable(false);
  let posted = false;
  const coordinator = commands(workspace.access, {
    ...emptyClient(),
    async resumePromptQueue(_id, interruptId, operationId) {
      posted = true;
      return { operationId, interruptId, status: "released" };
    },
  });
  await coordinator.resumePromptQueue(sessionId, "30000000-0000-0000-0000-000000000003");
  assert.equal(posted, false);
  assert.equal(workspace.read().chats[sessionId]?.queueStart, undefined);
  assert.match(
    workspace.read().chats[sessionId]?.promptQueueError ?? "",
    /journal could not be saved/,
  );
});

for (const alreadySettled of [false, true])
  void test(`queue start coalesces observations during a ${alreadySettled ? "terminal" : "running"} read`, async () => {
    const workspace = fixture();
    const first = deferred<ReturnType<typeof snapshot>>();
    let reads = 0;
    const settled = snapshot({
      lastSettlement: { executionId: firstExecutionId, outcome: "completed" },
    });
    const running = snapshot({ unsettledExecutionId: firstExecutionId });
    const coordinator = commands(workspace.access, {
      ...emptyClient(),
      async enqueuePrompt(id, submission) {
        return { sessionId: id, submission, status: "queued" };
      },
      async getMessageReceipt(_, submissionId) {
        return receipt({
          submissionId,
          text: "submitted text",
          expectedHistoryRevision: 7,
          llmSelection: selection,
        });
      },
      async getSnapshot() {
        return ++reads === 1 ? first.promise : settled;
      },
    });
    await coordinator.enqueuePrompt(sessionId, snapshot(), selection);
    coordinator.observeSnapshot(running, null, nextSnapshotOrder());
    await flush();
    for (let i = 0; i < 3; i++) coordinator.observeSnapshot(settled, null, nextSnapshotOrder());
    assert.equal(reads, 1);
    first.resolve(alreadySettled ? settled : running);
    await flush();
    assert.equal(reads, alreadySettled ? 1 : 2);
    assert.equal(workspace.durable().chats[sessionId]?.queueStart, undefined);
    assert.equal(coordinator.canClose(sessionId, "idle"), true);
  });

void test("queue Resume rechecks a busy receipt and then a busy release snapshot without replay", async () => {
  const workspace = fixture();
  const missing = deferred<QueueResumeReceipt | null>();
  const running = deferred<ReturnType<typeof snapshot>>();
  let receipts = 0,
    snapshots = 0,
    posts = 0;
  const coordinator = commands(workspace.access, {
    ...emptyClient(),
    async resumePromptQueue() {
      posts++;
      throw new Error("lost");
    },
    async getPromptQueueResumeReceipt(_, operationId) {
      if (++receipts === 1) return missing.promise;
      return { operationId, interruptId: firstExecutionId, status: "released" };
    },
    async getSnapshot() {
      return ++snapshots === 1 ? running.promise : snapshot();
    },
  });
  await coordinator.resumePromptQueue(sessionId, firstExecutionId);
  const operationId = workspace.durable().chats[sessionId]!.queueStart!.operationId;
  const observe = () => coordinator.observeSnapshot(snapshot(), null, nextSnapshotOrder());
  observe();
  observe();
  assert.equal(receipts, 1);
  missing.resolve(null);
  await flush();
  assert.equal(receipts, 2);
  assert.equal(snapshots, 1);
  observe();
  observe();
  assert.equal(snapshots, 1);
  running.resolve(snapshot({ promptQueueResumeOperationId: operationId }));
  await flush();
  assert.equal(snapshots, 2);
  assert.equal(posts, 1);
  assert.equal(workspace.durable().chats[sessionId]?.queueStart, undefined);
});

for (const retry of [false, true])
  void test(`a removed prompt receipt on ${retry ? "retry" : "check"} retires its exact start`, async () => {
    const workspace = fixture();
    let posts = 0;
    const coordinator = commands(workspace.access, {
      ...emptyClient(),
      async enqueuePrompt(_, submission) {
        if (++posts === 1) throw new Error("lost");
        return { sessionId, submission, status: "removed" };
      },
      async getPromptQueueReceipt() {
        const submission = workspace.durable().chats[sessionId]!.pendingPrompt!.original;
        return { sessionId, submission, status: "removed" };
      },
    });
    await coordinator.enqueuePrompt(sessionId, snapshot(), selection);
    assert.ok(workspace.durable().chats[sessionId]?.queueStart);
    const receipt = retry
      ? await coordinator.retryEnqueuePrompt(sessionId)
      : await withVisibleDocument(() => coordinator.checkPromptQueueReceipt(sessionId));
    assert.equal(receipt?.status, "removed");
    assert.equal(posts, retry ? 2 : 1);
    assert.equal(workspace.durable().chats[sessionId]?.queueStart, undefined);
  });
