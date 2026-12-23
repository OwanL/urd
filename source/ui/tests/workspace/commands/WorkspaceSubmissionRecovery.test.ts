import assert from "node:assert/strict";
import test from "node:test";
import { appendDraftImage, editDraft } from "../../../src/chat/ChatState.ts";
import { RequestError } from "../../../src/http/RequestError.ts";
import type { UserMessageSubmission } from "../../../src/sessions/inputs/UserMessageSubmission.ts";
import { deferred } from "../../support/Deferred.ts";
import {
  firstExecutionId,
  nextExecutionId,
  selection,
  sessionId,
  snapshot,
} from "../../support/fixtures/SessionSnapshots.ts";
import {
  commands,
  emptyClient,
  fixture,
  receipt,
  withPendingSubmission,
  withVisibleDocument,
} from "./WorkspaceCommandsFixture.ts";

const original: UserMessageSubmission = {
  submissionId: "30000000-0000-0000-0000-000000000001",
  expectedHistoryRevision: 7,
  text: "submitted text",
  llmSelection: selection,
};

function restoredSubmission(preserveDraft = false) {
  const workspace = fixture();
  workspace.access.updateChat(sessionId, (chat) =>
    withPendingSubmission(chat, original, preserveDraft),
  );
  assert.equal(workspace.reload().chats[sessionId]?.pending?.status, "uncertain");
  return workspace;
}

for (const preserveDraft of [false, true]) {
  void test(`checking a saved ${preserveDraft ? "resend" : "Send"} resolves the exact receipt without reposting`, async () => {
    const workspace = restoredSubmission(preserveDraft);
    const reads: string[][] = [];
    let posts = 0;
    const coordinator = commands(workspace.access, {
      ...emptyClient(async () => {
        posts++;
        throw new Error("must not dispatch");
      }),
      async getMessageReceipt(id, submissionId) {
        reads.push([id, submissionId]);
        return receipt(original);
      },
    });
    await withVisibleDocument(() => coordinator.checkReceipt(sessionId));
    assert.deepEqual(reads, [[sessionId, original.submissionId]]);
    assert.equal(posts, 0);
    const chat = workspace.reload().chats[sessionId]!;
    assert.equal(chat.pending, null);
    assert.equal(chat.knownExecutionId, firstExecutionId);
    assert.equal(chat.draft, preserveDraft ? original.text : "");
  });
}

void test("a missing receipt leaves explicit retry to replay the saved submission, not newer edits", async () => {
  const workspace = restoredSubmission();
  workspace.access.updateChat(sessionId, (chat) => editDraft(chat, "newer draft"));
  const posts: UserMessageSubmission[] = [];
  const coordinator = commands(
    workspace.access,
    emptyClient(async (_id, submission) => {
      posts.push(submission);
      assert.equal(workspace.durable().chats[sessionId]?.pending?.status, "sending");
      return receipt(submission);
    }),
  );
  await withVisibleDocument(() => coordinator.checkReceipt(sessionId));
  assert.equal(posts.length, 0);
  assert.equal(workspace.read().chats[sessionId]?.pending?.status, "uncertain");
  await coordinator.retryOriginalSubmission(sessionId);
  assert.deepEqual(posts, [original]);
  const chat = workspace.reload().chats[sessionId]!;
  assert.equal(chat.pending, null);
  assert.equal(chat.draft, "newer draft");
});

void test("retry replays the exact image-only journal after reload", async () => {
  const workspace = fixture();
  const image = { imageId: "image", width: 4, height: 5 };
  const submission = {
    ...original,
    text: "",
    imageIds: [image.imageId],
    llmSelection: { ...selection, supportsImages: true },
  };
  workspace.access.updateChat(sessionId, (chat) =>
    withPendingSubmission(appendDraftImage(editDraft(chat, ""), image), submission),
  );
  workspace.reload();
  const coordinator = commands(
    workspace.access,
    emptyClient(async (_id, body) => {
      assert.deepEqual(body, submission);
      return receipt(body);
    }),
  );
  assert.equal((await coordinator.retryOriginalSubmission(sessionId))?.acceptance, "accepted");
  assert.deepEqual(workspace.reload().chats[sessionId]?.draftImages, []);
});

for (const accepted of [false, true]) {
  void test(`a 400 retry checks the original receipt and ${accepted ? "recovers acceptance" : "retains uncertainty"}`, async () => {
    const workspace = restoredSubmission();
    const reads: string[][] = [];
    const coordinator = commands(workspace.access, {
      ...emptyClient(async () => {
        throw new RequestError(400, null);
      }),
      async getMessageReceipt(id, submissionId) {
        reads.push([id, submissionId]);
        return accepted ? receipt(original) : null;
      },
    });
    await coordinator.retryOriginalSubmission(sessionId);
    assert.deepEqual(reads, [[sessionId, original.submissionId]]);
    const chat = workspace.read().chats[sessionId]!;
    if (accepted) {
      assert.equal(chat.pending, null);
      assert.equal(chat.draft, "");
    } else {
      assert.deepEqual(chat.pending?.original, original);
      assert.equal(chat.pending?.status, "uncertain");
    }
  });
}

void test("a newer compaction settlement releases the known execution after one snapshot check", async () => {
  const workspace = restoredSubmission();
  const compacted = snapshot({
    lastSettlement: { executionId: nextExecutionId, outcome: "completed" },
  });
  const checked = deferred<typeof compacted>();
  const snapshotReads: string[] = [];
  const coordinator = commands(workspace.access, {
    ...emptyClient(),
    getMessageReceipt: async () => receipt(original),
    getSnapshot: (id) => {
      snapshotReads.push(id);
      return checked.promise;
    },
  });
  await withVisibleDocument(() => coordinator.checkReceipt(sessionId));
  workspace.access.updateChat(sessionId, (chat) => editDraft(chat, "next prompt"));
  coordinator.observeSnapshot(compacted, null);
  coordinator.observeSnapshot(compacted, null);
  assert.equal(workspace.read().chats[sessionId]?.knownExecutionId, firstExecutionId);
  checked.resolve(compacted);
  await checked.promise;
  assert.deepEqual(snapshotReads, [sessionId]);
  assert.equal(workspace.reload().chats[sessionId]?.draft, "next prompt");
  assert.equal(workspace.read().chats[sessionId]?.knownExecutionId, null);
});

void test("an execution check cannot clear a newer accepted execution", async () => {
  const workspace = restoredSubmission();
  const checked = deferred<ReturnType<typeof snapshot>>();
  const coordinator = commands(workspace.access, {
    ...emptyClient(),
    getMessageReceipt: async () => receipt(original),
    getSnapshot: () => checked.promise,
  });
  await withVisibleDocument(() => coordinator.checkReceipt(sessionId));
  coordinator.observeSnapshot(snapshot(), null);
  workspace.access.updateChat(sessionId, (chat) => ({
    ...chat,
    knownExecutionId: nextExecutionId,
  }));
  checked.resolve(snapshot());
  await checked.promise;
  assert.equal(workspace.read().chats[sessionId]?.knownExecutionId, nextExecutionId);
});
