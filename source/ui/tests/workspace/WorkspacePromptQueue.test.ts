import assert from "node:assert/strict";
import { test } from "node:test";
import { appendDraftImage, capturePromptDraft, editDraft } from "../../chat/ChatState.ts";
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

void test("retries an uncertain queue submission with exactly the saved payload after reload", async () => {
  const workspace = fixture();
  const posts: UserMessageSubmission[] = [];
  const client = {
    ...emptyClient(),
    async enqueuePrompt(id: string, submission: UserMessageSubmission) {
      posts.push(submission);
      if (posts.length === 1) throw new Error("connection lost after posting");
      return { sessionId: id, submission, status: "dispatched" as const };
    },
  };
  const coordinator = commands(workspace.access, client);
  assert.equal(await coordinator.enqueuePrompt(sessionId, snapshot(), selection), null);
  assert.equal(workspace.reload().chats[sessionId]?.pendingPrompt?.status, "uncertain");
  const retry = await commands(workspace.access, client).retryEnqueuePrompt(sessionId);
  assert.equal(retry?.status, "dispatched");
  assert.equal(posts.length, 2);
  assert.deepEqual(posts[0], posts[1]);
  assert.equal(workspace.read().chats[sessionId]?.pendingPrompt, undefined);
  assert.equal(workspace.read().chats[sessionId]?.draft, "");
});
