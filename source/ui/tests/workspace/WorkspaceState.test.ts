import assert from "node:assert/strict";
import test from "node:test";
import {
  applyContinuationReceipt,
  applyReceipt,
  beginContinuation,
  beginSubmission,
  editDraft,
  executionSettled,
  newChat,
} from "../../chat/ChatState.ts";
import {
  applySessionTitle,
  decodeWorkspace,
  emptyWorkspace,
  encodeWorkspace,
  mergeWorkspaceSessions,
  removeWorkspaceSessions,
} from "../../workspace/WorkspaceState.ts";
import { reorderWorkspaceTab, toggleWorkspaceTabPin } from "../../workspace/WorkspaceTabs.ts";
import type { WorkspaceState } from "../../workspace/WorkspaceState.ts";
import type { LlmSelection } from "../../providers/LlmSelection.ts";
import type { SessionSnapshot } from "../../sessions/SessionSnapshot.ts";
import type {
  ContinuationReceipt,
  ContinuationSubmission,
} from "../../sessions/inputs/Continuation.ts";
import type {
  UserMessageReceipt,
  UserMessageSubmission,
} from "../../sessions/inputs/UserMessageSubmission.ts";

const sessionId = "10000000-0000-0000-0000-000000000001";
const executionId = "20000000-0000-0000-0000-000000000002";
const selection: LlmSelection = {
  connection: {
    id: "50000000-0000-0000-0000-000000000005",
    name: "Saved connection 雪",
    route: "chatGpt",
    api: "openAIResponses",
    endpoint: "https://provider.example/v1/",
    authentication: "oAuth",
  },
  modelId: "provider/model-id",
  family: "openAI",
  supportsImages: false,
  contextWindow: null,
  reasoningEffort: null,
};
void test("causal snapshot reads release accepted work outside the recent window without trusting an earlier read", () => {
  const newer = "20000000-0000-0000-0000-000000000003";
  const snapshot: SessionSnapshot = {
    sessionId,
    historyRevision: 7,
    workingDirectory: null,
    canChangeWorkingDirectory: false,
    admissionFenced: false,
    canContinue: false,
    unsettledExecutionId: null,
    stopRequested: false,
    lastSettlement: { executionId: newer, outcome: "completed" },
    latestLlmSelection: selection,
    firstUserPreview: "first user input",
    title: null,
    pruning: null,
    pendingInputs: [],
  };
  assert.equal(executionSettled(snapshot, executionId, null), false);
  assert.equal(executionSettled(snapshot, executionId, newer), false);
  assert.equal(executionSettled(snapshot, executionId, executionId), true);
  assert.equal(
    executionSettled({ ...snapshot, unsettledExecutionId: executionId }, executionId, executionId),
    false,
  );
  assert.equal(
    executionSettled({ ...snapshot, unsettledExecutionId: newer }, executionId, executionId),
    true,
  );
  assert.equal(
    executionSettled(
      { ...snapshot, lastSettlement: { executionId, outcome: "cancelled" } },
      executionId,
      null,
    ),
    true,
  );
});

const original: UserMessageSubmission = {
  submissionId: "30000000-0000-0000-0000-000000000003",
  expectedHistoryRevision: 7,
  text: "  unchanged\r\nUnicode: 雪 🦉\t  ",
  llmSelection: selection,
};
const receipt: UserMessageReceipt = {
  sessionId,
  submission: original,
  acceptance: "accepted",
  refusalReason: null,
  executionId,
};
const continuation: ContinuationSubmission = {
  operationId: "60000000-0000-0000-0000-000000000006",
  expectedHistoryRevision: 7,
  expectedLastExecutionId: executionId,
  llmSelection: selection,
};
const continuationReceipt: ContinuationReceipt = {
  sessionId,
  operationId: continuation.operationId,
  executionId: continuation.operationId,
};

function sending(submission = original) {
  return beginSubmission(editDraft(newChat(submission.llmSelection), submission.text), submission);
}

function workspace(): WorkspaceState {
  return {
    version: 8,
    tabs: [sessionId],
    activeId: sessionId,
    chats: { [sessionId]: sending() },
    lastSelection: selection,
  };
}

void test("new state is independent, empty and does not invent a selection", () => {
  assert.deepEqual(emptyWorkspace(), {
    version: 8,
    tabs: [],
    activeId: null,
    chats: {},
    lastSelection: null,
  });
  assert.notEqual(emptyWorkspace().chats, emptyWorkspace().chats);
  const chat = newChat(null);
  assert.equal(chat.selection, null);
  assert.equal(chat.draft, "");
  assert.equal(chat.draftVersion, 0);
  assert.equal(chat.pending, null);
  assert.equal(chat.pendingContinuation, null);
  assert.equal(chat.knownExecutionId, null);
  assert.equal(chat.error, null);
  assert.equal(typeof chat.title, "string");
  assert.equal(chat.titleProvenance, "placeholder");
  assert.deepEqual(decodeWorkspace(encodeWorkspace(emptyWorkspace())), emptyWorkspace());
});

void test("session discovery appends missing tabs without changing the local workspace", () => {
  const before = workspace();
  const reopened = "reopened";
  before.chats[reopened] = editDraft(newChat(null), "Preserved draft");

  const next = mergeWorkspaceSessions(before, ["newest", reopened, sessionId, "older", "newest"]);
  assert.deepEqual(next.tabs, [sessionId, "newest", reopened, "older"]);
  assert.equal(next.activeId, sessionId);
  assert.equal(next.chats[sessionId], before.chats[sessionId]);
  assert.equal(next.chats[reopened], before.chats[reopened]);
  assert.deepEqual(next.chats.older, newChat(null));
  assert.equal(mergeWorkspaceSessions(next, next.tabs), next);
});

void test("pins reorder only the strip, survive reload, and disappear on confirmed removal", () => {
  const before = mergeWorkspaceSessions(workspace(), ["second", "third", "fourth"]);
  const pinned = toggleWorkspaceTabPin(toggleWorkspaceTabPin(before, "third"), "second");
  assert.deepEqual(pinned.tabPins?.ids, ["third", "second"]);
  assert.deepEqual(pinned.tabs, ["third", "second", sessionId, "fourth"]);
  assert.equal(pinned.activeId, before.activeId);
  assert.equal(pinned.chats, before.chats);
  assert.equal(toggleWorkspaceTabPin(pinned, "missing"), pinned);

  const saved = decodeWorkspace(encodeWorkspace(pinned));
  assert.deepEqual(saved.tabPins, pinned.tabPins);
  assert.equal(saved.chats[sessionId]?.pending?.status, "uncertain");
  const unpinned = toggleWorkspaceTabPin(saved, "third");
  assert.deepEqual(unpinned.tabs, ["second", "third", sessionId, "fourth"]);
  const removed = removeWorkspaceSessions(unpinned, new Set(["second"]));
  assert.deepEqual(removed.tabPins?.ids, []);
  assert.deepEqual(removed.tabs, ["third", sessionId, "fourth"]);
});

void test("reordering across a missing visible boundary stays in the original pin group", () => {
  const before = mergeWorkspaceSessions(workspace(), ["second", "third", "fourth"]);
  const pinned = toggleWorkspaceTabPin(toggleWorkspaceTabPin(before, "third"), "second");
  const movePinned = reorderWorkspaceTab(pinned, "third", null);
  assert.deepEqual(movePinned.tabPins?.ids, ["second", "third"]);
  assert.deepEqual(movePinned.tabs, ["second", "third", sessionId, "fourth"]);
  const moveRegular = reorderWorkspaceTab(movePinned, "fourth", "second");
  assert.deepEqual(moveRegular.tabs, ["second", "third", "fourth", sessionId]);
  assert.equal(reorderWorkspaceTab(moveRegular, "fourth", "second"), moveRegular);
});

void test("an incompatible pin record is discarded without losing drafts or command journals", () => {
  const before = workspace();
  for (const tabPins of [
    { version: 2, ids: [sessionId] },
    { version: 1, ids: ["missing"] },
  ]) {
    const saved = decodeWorkspace(JSON.stringify({ ...before, tabPins }));
    assert.equal(saved.tabPins, undefined);
    assert.deepEqual(saved.tabs, before.tabs);
    assert.equal(saved.chats[sessionId]?.draft, before.chats[sessionId]?.draft);
    assert.deepEqual(saved.chats[sessionId]?.pending?.original, original);
  }
});

void test("an inactive tab's title leaves its draft, pending send and navigation intact", () => {
  const before = workspace();
  const activeId = "active";
  before.tabs.push(activeId);
  before.chats[activeId] = newChat(null);
  before.activeId = activeId;
  assert.equal(applySessionTitle(before, sessionId, null), before);
  assert.equal(applySessionTitle(before, "missing", "Backend title"), before);

  const after = applySessionTitle(before, sessionId, "Backend title");
  assert.deepEqual(after, {
    ...before,
    chats: {
      ...before.chats,
      [sessionId]: {
        ...before.chats[sessionId],
        title: "Backend title",
        titleProvenance: "generated",
      },
    },
  });
  assert.equal(applySessionTitle(after, sessionId, "Backend title"), after);
  assert.equal(applySessionTitle(after, sessionId, null), after);
});

void test("draft edits increment the version without mutating earlier state", () => {
  const chat = newChat(selection);
  const edited = editDraft(chat, original.text);
  const repeated = editDraft(edited, original.text);
  assert.equal(chat.draft, "");
  assert.equal(chat.draftVersion, 0);
  assert.equal(edited.draft, original.text);
  assert.equal(edited.draftVersion, 1);
  assert.equal(repeated.draftVersion, 2);
  assert.equal(edited.selection, selection);
});

void test("beginSubmission saves the full original and version and clears an old error", () => {
  const chat = { ...editDraft(newChat(null), original.text), error: "Previous refusal" };
  const pending = beginSubmission(chat, original);
  assert.deepEqual(pending.pending, {
    original,
    draftVersion: 1,
    draftImagesVersion: 0,
    status: "sending",
  });
  assert.equal(pending.error, null);
  assert.equal(pending.draft, original.text);
  assert.equal(chat.pending, null);
  assert.equal(chat.error, "Previous refusal");
  assert.notEqual(pending.pending?.original, original);
  assert.notEqual(pending.pending?.original.llmSelection?.connection, selection.connection);
});

void test("Continue journals reload as uncertain and accepted receipts preserve the draft and title", () => {
  const draft = "Draft typed before Continue";
  const pending = beginContinuation(editDraft(newChat(selection), draft), continuation);
  const saved: WorkspaceState = {
    ...emptyWorkspace(),
    tabs: [sessionId],
    activeId: sessionId,
    chats: { [sessionId]: pending },
    lastSelection: selection,
  };
  const restored = decodeWorkspace(encodeWorkspace(saved)).chats[sessionId]!;
  assert.equal(restored.pendingContinuation?.status, "uncertain");
  assert.deepEqual(restored.pendingContinuation?.original, continuation);

  const accepted = applyContinuationReceipt(
    restored,
    sessionId,
    JSON.parse(JSON.stringify(continuationReceipt)),
  );
  assert.equal(accepted.pendingContinuation, null);
  assert.equal(accepted.knownExecutionId, continuation.operationId);
  assert.equal(accepted.draft, draft);
  assert.equal(accepted.title, "New chat");
  assert.equal(accepted.titleProvenance, "placeholder");
  assert.throws(() =>
    decodeWorkspace(
      JSON.stringify({
        ...saved,
        chats: { [sessionId]: { ...pending, knownExecutionId: executionId } },
      }),
    ),
  );
  assert.throws(() => applyContinuationReceipt(restored, "other", continuationReceipt));
  assert.throws(() =>
    applyContinuationReceipt(restored, sessionId, {
      ...continuationReceipt,
      operationId: "70000000-0000-0000-0000-000000000007",
      executionId: "70000000-0000-0000-0000-000000000007",
    }),
  );
  assert.throws(() =>
    applyContinuationReceipt(restored, sessionId, {
      ...continuationReceipt,
      executionId: "70000000-0000-0000-0000-000000000007",
    }),
  );
});

void test("an exact accepted receipt clears only the submitted draft and records execution identity", () => {
  const chat = sending();
  const updated = applyReceipt(chat, sessionId, JSON.parse(JSON.stringify(receipt)));
  assert.equal(updated.draft, "");
  assert.equal(updated.draftVersion, chat.draftVersion);
  assert.equal(updated.pending, null);
  assert.equal(updated.knownExecutionId, executionId);
  assert.equal(updated.error, null);
  assert.equal(chat.draft, original.text);
  assert.notEqual(chat.pending, null);
});

void test("a receipt without its original selection cannot resolve an uncertain Send", () => {
  const submission = { ...original, llmSelection: null };
  const chat = sending(submission);
  assert.throws(
    () => applyReceipt(chat, sessionId, { ...receipt, submission }),
    /Invalid message receipt/,
  );
  assert.equal(chat.pending?.status, "sending");
  assert.equal(chat.draft, submission.text);
});

void test("a later edit is preserved even when its text is changed back to the original", () => {
  const chat = sending();
  for (const edited of [
    editDraft(chat, "New draft"),
    editDraft(editDraft(chat, "x"), original.text),
  ]) {
    const updated = applyReceipt(edited, sessionId, receipt);
    assert.equal(updated.draft, edited.draft);
    assert.equal(updated.draftVersion, edited.draftVersion);
    assert.equal(updated.pending, null);
    assert.equal(updated.knownExecutionId, executionId);
  }
  const unrelated = beginSubmission(editDraft(newChat(null), "Unrelated draft"), original);
  assert.equal(applyReceipt(unrelated, sessionId, receipt).draft, "Unrelated draft");
});

void test("every refusal preserves the draft and reports its actual reason", () => {
  const errors = new Set<string>();
  for (const refusalReason of [
    "staleRevision",
    "capacity",
    "stopping",
    "selectionLocked",
  ] as const) {
    const chat = { ...sending(), knownExecutionId: executionId };
    const updated = applyReceipt(chat, sessionId, {
      ...receipt,
      acceptance: "refused",
      refusalReason,
      executionId: null,
    });
    assert.equal(updated.draft, original.text);
    assert.equal(updated.draftVersion, chat.draftVersion);
    assert.equal(updated.pending, null);
    assert.equal(updated.knownExecutionId, null);
    assert.ok(updated.error);
    errors.add(updated.error);
  }
  assert.equal(errors.size, 4);
});

void test("foreign sessions, absent pending submissions and full original mismatches throw", () => {
  const chat = sending();
  assert.throws(() => applyReceipt(chat, "another-session", receipt), /another session/);
  assert.throws(() => applyReceipt(newChat(null), sessionId, receipt), /original submission/);
  const changes: Partial<UserMessageSubmission>[] = [
    { submissionId: "another-submission" },
    { expectedHistoryRevision: 8 },
    { text: original.text.trim() },
    { text: original.text.replace("\r\n", "\n") },
    { llmSelection: { ...selection, modelId: "another-model" } },
    { llmSelection: { ...selection, family: "anthropic" } },
    { llmSelection: { ...selection, supportsImages: true } },
    { llmSelection: { ...selection, contextWindow: 32_768 } },
    { llmSelection: { ...selection, reasoningEffort: "high" } },
    ...Object.entries({
      id: "another-connection",
      name: "Renamed connection",
      route: "custom",
      api: "openAIChatCompletions",
      endpoint: "https://other.example/v1/",
      authentication: "apiKey",
    }).map(([key, value]) => ({
      llmSelection: { ...selection, connection: { ...selection.connection, [key]: value } },
    })),
  ];
  for (const change of changes)
    assert.throws(
      () => applyReceipt(chat, sessionId, { ...receipt, submission: { ...original, ...change } }),
      /original submission/,
    );
  assert.equal(chat.draft, original.text);
  assert.equal(chat.pending?.status, "sending");
});

void test("original matching is independent of JSON property order", () => {
  const submission = {
    llmSelection: {
      supportsImages: selection.supportsImages,
      contextWindow: selection.contextWindow,
      family: selection.family,
      reasoningEffort: selection.reasoningEffort,
      modelId: selection.modelId,
      connection: Object.fromEntries(Object.entries(selection.connection).reverse()),
    },
    text: original.text,
    expectedHistoryRevision: original.expectedHistoryRevision,
    submissionId: original.submissionId,
  };
  assert.equal(applyReceipt(sending(), sessionId, { ...receipt, submission }).draft, "");
});

void test("malformed acceptance decisions never resolve a pending Send", () => {
  const invalid: unknown[] = [
    null,
    [],
    {},
    { ...receipt, sessionId: null },
    { ...receipt, acceptance: "completed" },
    { ...receipt, acceptance: true },
    { ...receipt, executionId: null },
    { ...receipt, executionId: "  " },
    { ...receipt, executionId: 1 },
    { ...receipt, executionId: undefined },
    { ...receipt, refusalReason: "capacity" },
    { ...receipt, refusalReason: undefined },
    { ...receipt, acceptance: "refused", executionId: null },
    { ...receipt, acceptance: "refused", refusalReason: "capacity" },
    { ...receipt, acceptance: "refused", refusalReason: "unknown", executionId: null },
    { ...receipt, acceptance: "refused", refusalReason: "toString", executionId: null },
    { ...receipt, submission: { ...original, llmSelection: undefined } },
    { ...receipt, submission: { ...original, expectedHistoryRevision: -1 } },
    {
      ...receipt,
      submission: { ...original, llmSelection: { ...selection, connection: { id: "x" } } },
    },
  ];
  const chat = sending();
  for (const value of invalid) assert.throws(() => applyReceipt(chat, sessionId, value), TypeError);
  assert.equal(chat.pending?.status, "sending");
});

void test("reload keeps the complete original but marks every saved Send uncertain", () => {
  const state = workspace();
  state.chats[sessionId] = {
    ...state.chats[sessionId]!,
    title: "Backend title",
    titleProvenance: "generated",
  };
  state.tabs.push("second");
  state.chats.second = sending({ ...original, llmSelection: null });
  const raw = encodeWorkspace(state);
  const reloaded = decodeWorkspace(raw);
  for (const id of state.tabs) {
    const before = state.chats[id]!;
    const after = reloaded.chats[id]!;
    assert.equal(after.pending?.status, "uncertain");
    assert.deepEqual(after.pending?.original, before.pending?.original);
    assert.equal(after.pending?.draftVersion, before.pending?.draftVersion);
    assert.equal(after.draft, before.draft);
    assert.equal(after.title, before.title);
    assert.equal(after.titleProvenance, before.titleProvenance);
  }
  assert.equal(state.chats[sessionId]?.pending?.status, "sending");
  assert.deepEqual(decodeWorkspace(encodeWorkspace(reloaded)), reloaded);
  assert.equal(applyReceipt(reloaded.chats[sessionId]!, sessionId, receipt).draft, "");
});

void test("reload retains later edits while reconciling an uncertain submission", () => {
  const state = workspace();
  state.chats[sessionId] = editDraft(state.chats[sessionId]!, "Saved later draft");
  const restored = decodeWorkspace(encodeWorkspace(state)).chats[sessionId]!;
  const resolved = applyReceipt(restored, sessionId, receipt);
  assert.equal(resolved.draft, "Saved later draft");
  assert.equal(resolved.pending, null);
});

void test("version 6 saved workspaces are discarded, not migrated", () => {
  const saved = { ...workspace(), version: 6 };
  assert.throws(() => decodeWorkspace(JSON.stringify(saved)), TypeError);
});

void test("corrupt saved structure throws instead of resetting or discarding drafts", () => {
  for (const raw of ["", "{", "null", "[]", "{}", '"workspace"'])
    assert.throws(() => decodeWorkspace(raw));

  const invalid: unknown[] = [
    { ...workspace(), version: 1 },
    { ...workspace(), version: 2 },
    { ...workspace(), version: 3 },
    { ...workspace(), version: 4 },
    { ...workspace(), version: 5 },
    { ...workspace(), version: 6 },
    { ...workspace(), version: 7 },
    { ...workspace(), version: 9 },
    { ...workspace(), tabs: [sessionId, sessionId] },
    { ...workspace(), tabs: ["missing"] },
    { ...workspace(), tabs: [1] },
    { ...workspace(), activeId: "missing" },
    { ...workspace(), chats: [] },
    { ...workspace(), lastSelection: undefined },
    { ...workspace(), lastSelection: { ...selection, connection: { id: "x" } } },
    { ...workspace(), lastSelection: { ...selection, family: "invalid" } },
    { ...workspace(), lastSelection: { ...selection, supportsImages: "yes" } },
    { ...workspace(), lastSelection: { ...selection, contextWindow: 0 } },
    { ...workspace(), lastSelection: { ...selection, contextWindow: 1.5 } },
    { ...workspace(), lastSelection: { ...selection, contextWindow: undefined } },
    { ...workspace(), lastSelection: { ...selection, family: undefined } },
    { ...workspace(), lastSelection: { ...selection, supportsImages: undefined } },
  ];
  const badChatMembers: Record<string, unknown>[] = [
    { draft: null },
    { draftVersion: -1 },
    { draftVersion: 1.5 },
    { draftVersion: Number.MAX_SAFE_INTEGER + 1 },
    { selection: undefined },
    { selection: { ...selection, connection: { ...selection.connection, route: "unknown" } } },
    { selection: { ...selection, family: "invalid" } },
    { selection: { ...selection, supportsImages: 1 } },
    { selection: { ...selection, contextWindow: -1 } },
    { selection: { ...selection, reasoningEffort: 3 } },
    { knownExecutionId: false },
    { title: null },
    { titleProvenance: "renamed" },
    { titleProvenance: null },
    { titleProvenance: 1 },
    { error: {} },
    { messageEdit: {} },
    {
      messageEdit: {
        target: { executionId, entryId: "entry", kind: "text", historyRevision: 0 },
        text: "edit",
        status: "editing",
        error: null,
      },
    },
    { pending: {} },
    { pending: { original, draftVersion: 1, status: "accepted" } },
    { pending: { original, draftVersion: 2, status: "sending" } },
    { pending: { original, draftVersion: -1, status: "sending" } },
    {
      pending: {
        original: { ...original, llmSelection: undefined },
        draftVersion: 1,
        status: "sending",
      },
    },
    { pending: { original: { ...original, text: null }, draftVersion: 1, status: "sending" } },
  ];
  for (const patch of badChatMembers)
    invalid.push({ ...workspace(), chats: { [sessionId]: { ...sending(), ...patch } } });
  for (const value of invalid)
    assert.throws(() => decodeWorkspace(JSON.stringify(value)), TypeError);
});

void test("encode rejects invalid state rather than silently serializing corrupt numeric data", () => {
  const state = workspace();
  state.chats[sessionId]!.draftVersion = Number.NaN;
  assert.throws(() => encodeWorkspace(state), TypeError);
});

void test("saved chat keys are own properties, including names inherited by ordinary objects", () => {
  const state = emptyWorkspace();
  state.tabs = ["toString"];
  assert.throws(() => decodeWorkspace(JSON.stringify(state)), TypeError);
  state.chats = Object.fromEntries([["__proto__", newChat(null)]]);
  state.tabs = ["__proto__"];
  state.activeId = "__proto__";
  const restored = decodeWorkspace(encodeWorkspace(state));
  assert.equal(Object.hasOwn(restored.chats, "__proto__"), true);
  assert.equal(Object.getPrototypeOf(restored.chats), Object.prototype);
});
