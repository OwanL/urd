import assert from "node:assert/strict";
import { test } from "node:test";
import { RequestError } from "../../http/RequestError.ts";
import { appendDraftImage, capturePromptDraft, editDraft } from "../../chat/ChatState.ts";
import type { QueueResumeReceipt } from "../../sessions/inputs/StartOperation.ts";
import { nextSnapshotOrder } from "../../sessions/SessionSnapshot.ts";
import type { UserMessageSubmission } from "../../sessions/inputs/UserMessageSubmission.ts";
import {
  commands,
  deferred,
  emptyClient,
  firstExecutionId,
  fixture,
  selection,
  sessionId,
  snapshot,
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

void test("waiting for an upload keeps the prompt and attachments captured at queue time", async () => {
  const workspace = fixture();
  const imageId = "30000000-0000-0000-0000-000000000001";
  const newerImageId = "30000000-0000-0000-0000-000000000002";
  const captured = capturePromptDraft(workspace.read().chats[sessionId]!, [imageId]);
  workspace.access.updateChat(sessionId, (chat) => {
    const first = appendDraftImage(chat, { imageId, width: 4, height: 4 });
    return appendDraftImage(editDraft(first, "newer text"), {
      imageId: newerImageId,
      width: 4,
      height: 4,
    });
  });
  const coordinator = commands(workspace.access, {
    ...emptyClient(),
    async enqueuePrompt(id, submission) {
      assert.equal(submission.text, "submitted text");
      assert.deepEqual(submission.imageIds, [imageId]);
      return { sessionId: id, submission, status: "queued" };
    },
  });
  const receipt = await coordinator.enqueuePrompt(
    sessionId,
    snapshot(),
    { ...selection, supportsImages: true },
    undefined,
    captured,
  );
  assert.equal(receipt?.status, "queued");
  assert.equal(workspace.read().chats[sessionId]?.draft, "newer text");
  assert.deepEqual(
    workspace.read().chats[sessionId]?.draftImages.map((image) => image.imageId),
    [imageId, newerImageId],
  );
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
  await new Promise<void>((resolve) => setImmediate(resolve));
  assert.equal(workspace.read().chats[sessionId]?.queueStart?.operationId, operationId);
  releaseStillActive = false;
  reloaded.observeSnapshot(snapshot(), null, nextSnapshotOrder());
  await new Promise<void>((resolve) => setImmediate(resolve));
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
    await new Promise<void>((resolve) => setImmediate(resolve));
    assert.equal(workspace.read().chats[sessionId]?.queueStart?.operationId, operationId);
    assert.equal(snapshots, 0);

    receipt = { operationId, interruptId: hold, status: "released" };
    reloaded.observeSnapshot(snapshot(), null, nextSnapshotOrder());
    await checked.promise;
    await new Promise<void>((resolve) => setImmediate(resolve));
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
