import assert from "node:assert/strict";
import test from "node:test";
import { MessageEditing } from "../../../src/chat/message-editing/MessageEditing.ts";
import { ReceiptRequests } from "../../../src/workspace/commands/ReceiptRequests.ts";
import { stubPageEvents } from "../../support/PageEvents.ts";
import { newChat } from "../../../src/chat/ChatState.ts";
import {
  decodeWorkspace,
  emptyWorkspace,
  encodeWorkspace,
} from "../../../src/workspace/WorkspaceState.ts";
import type { MessageEditingAccess } from "../../../src/chat/message-editing/MessageEditingAccess.ts";
import type { LlmSelection } from "../../../src/providers/LlmSelection.ts";
import type { MessageEditSubmission } from "../../../src/sessions/inputs/MessageEdit.ts";
import type {
  TranscriptEntryRef,
  TranscriptTextFacts,
} from "../../../src/sessions/transcript/Messages.ts";
import type { SessionClient } from "../../../src/sessions/SessionClient.ts";

const selection: LlmSelection = {
  connection: {
    id: "provider",
    name: "Test",
    route: "custom",
    api: "openAIResponses",
    endpoint: "http://127.0.0.1:1/v1/",
    authentication: "none",
  },
  modelId: "current-model",
  family: "other",
  supportsImages: false,
  contextWindow: null,
  reasoningEffort: "high",
};
const target: TranscriptEntryRef = {
  executionId: "old-run",
  entryId: "old-message",
  kind: "user",
  historyRevision: 3,
};
const cursor = {
  message: {
    executionId: target.executionId,
    messageId: target.entryId,
    role: "user" as const,
    historyRevision: 3,
  },
  segmentIndex: 0,
  utf8Offset: 0,
};
const facts: TranscriptTextFacts = {
  from: cursor,
  availableThrough: { ...cursor, segmentIndex: 1 },
  isClosed: true,
  finalOutputCommitted: false,
};

function fixture() {
  let state = emptyWorkspace();
  state.tabs = ["session"];
  state.activeId = "session";
  state.chats.session = { ...newChat(selection), draft: "untouched composer draft" };
  let saved = encodeWorkspace(state);
  let writable = true;
  const access: MessageEditingAccess = {
    read: () => state,
    updateChat: (id, update) => {
      state = { ...state, chats: { ...state.chats, [id]: update(state.chats[id]!) } };
      if (!writable) return false;
      saved = encodeWorkspace(state);
      return true;
    },
    canPersist: () => true,
  };
  const client: Pick<SessionClient, "getMessageContent" | "editMessage" | "getMessageEditReceipt"> =
    {
      getMessageContent: async (_id, from) => ({
        from,
        text: "original 雪🙂",
        next: facts.availableThrough,
        availableThrough: facts.availableThrough,
        hasMore: false,
        isClosed: true,
        finalOutputCommitted: false,
      }),
      editMessage: async (_id, command) => ({
        sessionId: "session",
        operationId: command.operationId,
        historyRevision: 4,
        executionId: "new-run",
      }),
      getMessageEditReceipt: async () => null,
    };
  return {
    access,
    client,
    read: () => state.chats.session!,
    reload: () => {
      state = decodeWorkspace(saved);
    },
    setWritable: (value: boolean) => {
      writable = value;
    },
    controller: (receipts = new ReceiptRequests(() => {})) =>
      new MessageEditing(client, access, receipts, () => {}),
  };
}

void test("image edits guard target identity and status, persist, and submit image-only drafts", async () => {
  const f = fixture();
  const controller = f.controller();
  const image = { imageId: "image-1", width: 20, height: 10 };
  const second = { imageId: "image-2", width: 10, height: 20 };
  await controller.open("session", target, facts, [image]);
  assert.equal(controller.appendImage("session", { ...target }, second), false);
  assert.equal(controller.removeImage("session", { ...target }, image.imageId), false);
  assert.equal(controller.appendImage("session", target, image), false);
  assert.equal(controller.appendImage("session", target, second), true);
  assert.equal(controller.removeImage("session", target, image.imageId), true);
  assert.equal(controller.removeImage("session", target, image.imageId), false);
  controller.change("session", "  ");
  const sent: MessageEditSubmission[] = [];
  f.client.editMessage = async (_id, command) => {
    sent.push(structuredClone(command));
    throw new Error("Lost acknowledgement");
  };
  await controller.save("session", selection);
  assert.equal(sent.length, 0);
  await controller.save("session", { ...selection, supportsImages: true });
  assert.deepEqual(sent[0]?.imageIds, [second.imageId]);
  assert.equal(controller.removeImage("session", target, second.imageId), false);
  f.reload();
  assert.deepEqual(f.read().messageEdit?.images, [second]);
  assert.deepEqual(f.read().messageEdit?.submission?.imageIds, [second.imageId]);
});

void test("removing all images sends an explicit empty list and rejects empty drafts", async () => {
  const f = fixture();
  const controller = f.controller();
  const image = { imageId: "image-1", width: 20, height: 10 };
  await controller.open("session", target, facts, [image]);
  assert.equal(controller.removeImage("session", target, image.imageId), true);
  const sent: MessageEditSubmission[] = [];
  f.client.editMessage = async (_id, command) => {
    sent.push(command);
    throw new Error("Lost acknowledgement");
  };
  controller.change("session", " ");
  await controller.save("session", selection);
  assert.equal(sent.length, 0);
  controller.change("session", "text");
  await controller.save("session", selection);
  assert.deepEqual(sent[0]?.imageIds, []);
});

void test("opening reads every page, cancel preserves history and composer draft, and reload retains an edit", async () => {
  const f = fixture();
  let reads = 0;
  f.client.getMessageContent = async (_id, from, _signal, purpose) => {
    assert.equal(purpose, "edit");
    reads++;
    const next = reads === 1 ? { ...cursor, utf8Offset: 4 } : facts.availableThrough;
    return {
      from: { utf8Offset: from.utf8Offset, segmentIndex: from.segmentIndex, message: from.message },
      text: reads === 1 ? "one " : "雪🙂",
      next,
      availableThrough: facts.availableThrough,
      hasMore: reads === 1,
      isClosed: true,
      finalOutputCommitted: false,
    };
  };
  const controller = f.controller();
  await controller.open("session", target, facts);
  assert.equal(reads, 2);
  assert.equal(f.read().messageEdit?.text, "one 雪🙂");
  controller.change("session", "changed text");
  f.reload();
  assert.equal(f.read().messageEdit?.text, "changed text");
  controller.cancel("session");
  assert.equal(f.read().messageEdit, undefined);
  assert.equal(f.read().draft, "untouched composer draft");
  assert.equal(f.read().knownExecutionId, null);

  const reopening = controller.open("session", target, structuredClone(facts));
  assert.equal(f.read().messageEdit?.status, "editing");
  assert.equal(f.read().messageEdit?.text, "one 雪🙂");
  await reopening;
  assert.equal(reads, 2);
});

void test("a replacement revision reads the original again even with identical message IDs", async () => {
  const f = fixture();
  const controller = f.controller();
  await controller.open("session", target, facts);
  controller.cancel("session");
  const message = { ...cursor.message, historyRevision: 4 };
  const availableThrough = { ...facts.availableThrough, message };
  const read = f.client.getMessageContent;
  f.client.getMessageContent = async (id, from) => ({
    ...(await read(id, from)),
    text: "replacement",
    next: availableThrough,
    availableThrough,
  });
  await controller.open(
    "session",
    { ...target, historyRevision: 4 },
    {
      ...facts,
      from: { ...cursor, message },
      availableThrough,
    },
  );
  assert.equal(f.read().messageEdit?.text, "replacement");
});

void test("a large original is never truncated to fit the reopen cache", async () => {
  const f = fixture();
  const controller = f.controller();
  const read = f.client.getMessageContent;
  const text = "x".repeat(64 * 1024) + "雪🙂";
  let reads = 0;
  f.client.getMessageContent = async (id, from) => {
    reads++;
    return { ...(await read(id, from)), text };
  };
  await controller.open("session", target, facts);
  controller.cancel("session");
  await controller.open("session", target, facts);
  assert.equal(f.read().messageEdit?.text, text);
  assert.equal(reads, 2);
});

void test("a failed second page leaves no partial draft to save or restore", async () => {
  const f = fixture();
  const read = f.client.getMessageContent;
  f.client.getMessageContent = async (id, from) => {
    if (from.utf8Offset) throw new Error("Page unavailable");
    return {
      ...(await read(id, from)),
      text: "one ",
      next: { ...from, utf8Offset: 4 },
      hasMore: true,
    };
  };
  const controller = f.controller();
  await controller.open("session", target, facts);
  assert.equal(f.read().messageEdit?.error, "Page unavailable");
  controller.change("session", "replacement");
  await controller.save("session", selection);
  assert.equal(f.read().messageEdit?.text, "");
  f.reload();
  assert.equal(f.read().messageEdit, undefined);

  await controller.open("session", target, facts);
  controller.cancel("session");
  f.client.getMessageContent = read;
  await controller.open("session", target, facts);
  assert.equal(f.read().messageEdit?.text, "original 雪🙂");
  assert.equal(f.read().messageEdit?.error, null);
});

void test("cancelling an unfinished message read aborts it without restoring the editor", async () => {
  const f = fixture();
  let observed: AbortSignal | undefined;
  f.client.getMessageContent = async (_id, _from, signal) => {
    observed = signal;
    return new Promise((_resolve, reject) =>
      signal?.addEventListener("abort", () => reject(signal.reason), { once: true }),
    );
  };
  const controller = f.controller();
  const opening = controller.open("session", target, facts);
  assert.equal(f.read().messageEdit?.status, "loading");
  controller.cancel("session");
  await opening;
  assert.equal(observed?.aborted, true);
  assert.equal(f.read().messageEdit, undefined);
  assert.equal(f.read().draft, "untouched composer draft");
});

void test("uncertain Save freezes text/model and reload reconciles its receipt without another edit", async (t) => {
  stubPageEvents(t);
  const f = fixture();
  let dispatched: MessageEditSubmission | undefined;
  let sends = 0;
  f.client.editMessage = async (_id, original) => {
    sends++;
    dispatched = original;
    assert.equal(f.read().messageEdit?.submission?.operationId, original.operationId);
    throw new Error("Lost acknowledgement");
  };
  const controller = f.controller();
  await controller.open("session", target, facts);
  controller.change("session", "  replacement 雪🙂\0  ");
  await controller.save("session", selection);
  assert.equal(f.read().messageEdit?.status, "uncertain");
  assert.equal(dispatched?.llmSelection.modelId, selection.modelId);
  assert.equal(dispatched?.llmSelection.reasoningEffort, "high");
  assert.notEqual(dispatched?.llmSelection, selection);
  controller.change("session", "must not replace an uncertain operation");
  controller.cancel("session");
  assert.equal(f.read().messageEdit?.text, dispatched?.text);
  f.reload();
  assert.equal(f.read().messageEdit?.submission?.operationId, dispatched?.operationId);
  f.client.getMessageEditReceipt = async (_id, operationId) => ({
    sessionId: "session",
    operationId,
    historyRevision: 4,
    executionId: "new-run",
  });
  const journal = f.read().messageEdit;
  const receipts = new ReceiptRequests(() => {});
  const restored = f.controller(receipts);
  const check = restored.reconcile("session");
  assert.equal(f.read().messageEdit, journal, "receipt progress belongs outside the draft");
  receipts.abortReads();
  await check;
  assert.equal(f.read().messageEdit, journal, "ignore a reply after cancellation");
  await restored.reconcile("session");
  assert.equal(sends, 1);
  assert.equal(f.read().messageEdit, undefined);
  assert.equal(f.read().knownExecutionId, "new-run");
  assert.equal(f.read().draft, "untouched composer draft");
});

void test("an edit preview cannot outlive its journal on a mismatched receipt", async (t) => {
  stubPageEvents(t);
  const f = fixture();
  const controller = f.controller();
  const accept = f.client.editMessage;
  f.client.editMessage = async (id, original) => ({
    ...(await accept(id, original)),
    sessionId: "another-session",
  });
  await controller.open("session", target, facts);
  await controller.save("session", selection);
  const original = f.read().messageEdit?.submission;
  assert.ok(original);
  assert.equal(controller.wasAccepted(original), false);
  const receipt = await accept("session", original);
  for (const mismatch of [{ historyRevision: 5 }, { operationId: "another-edit" }]) {
    f.client.getMessageEditReceipt = async () => ({ ...receipt, ...mismatch });
    await controller.reconcile("session");
    assert.equal(controller.wasAccepted(original), false);
  }
  f.client.getMessageEditReceipt = async () => receipt;
  await controller.reconcile("session");
  assert.ok(controller.wasAccepted(original));
  assert.equal(f.read().messageEdit, undefined);
});

void test("failed journals dispatch nothing and an explicit retry reuses the original Save", async (t) => {
  stubPageEvents(t);
  const f = fixture();
  const controller = f.controller();
  await controller.open("session", target, facts);
  let sends = 0;
  let first: MessageEditSubmission | undefined;
  f.client.editMessage = async (_id, command) => {
    sends++;
    if (!first) {
      first = structuredClone(command);
      throw new Error("Lost response");
    }
    assert.deepEqual(command, first);
    return {
      sessionId: "session",
      operationId: command.operationId,
      historyRevision: 4,
      executionId: "new-run",
    };
  };
  controller.change("session", "replacement");
  f.setWritable(false);
  await controller.save("session", selection);
  assert.equal(sends, 0);
  assert.equal(f.read().messageEdit?.status, "editing");
  assert.equal(f.read().messageEdit?.text, "replacement");
  f.setWritable(true);
  await controller.save("session", selection);
  assert.equal(sends, 1);
  await controller.reconcile("session");
  assert.equal(f.read().messageEdit?.status, "uncertain");
  await Promise.all([
    controller.reconcile("session", "retry"),
    controller.reconcile("session", "retry"),
  ]);
  assert.equal(sends, 2);
  assert.equal(f.read().knownExecutionId, "new-run");
});
