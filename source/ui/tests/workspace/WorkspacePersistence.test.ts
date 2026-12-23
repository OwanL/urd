import assert from "node:assert/strict";
import test from "node:test";
import { stubPageEvents } from "../support/PageEvents.ts";
import { createPersistedWorkspace } from "../../src/workspace/usePersistedWorkspace.ts";
import { WorkspacePersistence } from "../../src/workspace/WorkspacePersistence.ts";
import { appendDraftImage, editDraft, newChat } from "../../src/chat/ChatState.ts";
import { emptyWorkspace, removeWorkspaceSessions } from "../../src/workspace/WorkspaceState.ts";
import { selection } from "../support/fixtures/SessionSnapshots.ts";
import { withPendingSubmission } from "./commands/WorkspaceCommandsFixture.ts";
import type { ChatState } from "../../src/chat/ChatState.ts";

class MemoryStorage implements Storage {
  readonly values = new Map<string, string>();
  writes: string[] = [];

  get length(): number {
    return this.values.size;
  }

  clear(): void {
    this.values.clear();
  }

  getItem(key: string): string | null {
    return this.values.get(key) ?? null;
  }

  key(index: number): string | null {
    return [...this.values.keys()][index] ?? null;
  }

  removeItem(key: string): void {
    this.values.delete(key);
  }

  setItem(key: string, value: string): void {
    this.writes.push(key);
    this.values.set(key, String(value));
  }
}

const key = "urd.workspace.v1";
const sessionId = "10000000-0000-0000-0000-000000000001";
const otherId = "10000000-0000-0000-0000-000000000002";

function chat(draft = ""): ChatState {
  return draft ? editDraft(newChat(null), draft) : newChat(null);
}

function persistence(storage: Storage): WorkspacePersistence {
  return new WorkspacePersistence(() => storage, key);
}

void test("browser layouts are independent of draft and journal storage", () => {
  const storage = new MemoryStorage();
  const saved = persistence(storage);
  const state = emptyWorkspace();
  state.chats[sessionId] = chat("keep me");
  saved.save(state);
  const layout = {
    mode: "right" as const,
    maximized: true,
    split: 63.5,
    rect: { x: 20, y: 45, width: 500, height: 320 },
  };
  const browser = saved.browserLayout(sessionId);
  storage.writes.length = 0;
  browser.save(layout);
  assert.deepEqual(persistence(storage).browserLayout(sessionId).load(), layout);
  assert.equal(saved.browserLayout(otherId).load(), null);
  assert.equal(storage.writes.length, 1);
  const layoutKey = storage.writes[0]!;
  assert.notEqual(layoutKey, key);
  for (const raw of [
    "{",
    JSON.stringify({ ...layout, mode: "bad" }),
    JSON.stringify({ ...layout, split: 500 }),
    JSON.stringify({ ...layout, rect: { ...layout.rect, width: -1 } }),
  ]) {
    storage.setItem(layoutKey, raw);
    assert.equal(browser.load(), null);
  }
  assert.equal(saved.load().state.chats[sessionId]?.draft, "keep me");
  browser.save(layout);
  saved.save(emptyWorkspace(), new Set([sessionId]));
  assert.equal(browser.load(), null);

  const unavailable = new WorkspacePersistence(() => {
    throw new Error("Storage unavailable");
  }, key).browserLayout(sessionId);
  assert.equal(unavailable.load(), null);
  assert.doesNotThrow(() => unavailable.save(layout));
});

void test("image and text draft overlays reconcile independently", () => {
  const storage = new MemoryStorage();
  const saved = persistence(storage);
  const state = emptyWorkspace();
  state.tabs = [sessionId];
  state.activeId = sessionId;
  state.chats[sessionId] = editDraft(newChat(null), "old");
  saved.save(state);
  const image = { imageId: "image", width: 3, height: 4 };
  saved.saveDraft(sessionId, appendDraftImage(state.chats[sessionId]!, image));
  state.chats[sessionId] = editDraft(state.chats[sessionId]!, "new");
  saved.save(state);
  const restored = saved.load().state.chats[sessionId]!;
  assert.equal(restored.draft, "new");
  assert.deepEqual(restored.draftImages, [image]);
});

void test("ordinary draft writes update one draft record without serializing the workspace", () => {
  const storage = new MemoryStorage();
  const saved = persistence(storage);
  const state = emptyWorkspace();
  state.tabs = [sessionId];
  state.activeId = sessionId;
  state.chats[sessionId] = newChat(null);
  saved.save(state);
  storage.writes.length = 0;

  saved.saveDraft(sessionId, chat("new draft"));

  assert.deepEqual(storage.writes, [`${key}.draft.${sessionId}`]);
  assert.equal(storage.getItem(key), JSON.stringify(state));
  assert.deepEqual(saved.load().state.chats[sessionId]?.draft, "new draft");
});

void test("a disposed workspace cannot overwrite its replacement's draft", (t) => {
  stubPageEvents(t);
  const saved = persistence(new MemoryStorage());
  const state = emptyWorkspace();
  state.tabs = [sessionId];
  state.activeId = sessionId;
  state.chats[sessionId] = chat();
  saved.save(state);
  const first = createPersistedWorkspace(saved, () => {});
  const dispose = first.mount();
  assert.ok(first.editDraft(sessionId, "first"));
  dispose();
  const replacement = createPersistedWorkspace(saved, () => {});
  const unmount = replacement.mount();
  assert.ok(replacement.editDraft(sessionId, "newer"));
  const accepted = first.editDraft(sessionId, "late");
  unmount();
  assert.equal(saved.load().state.chats[sessionId]?.draft, "newer");
  assert.equal(accepted, false);
});

void test("a synchronous workspace journal wins ties with a stale draft overlay", () => {
  const storage = new MemoryStorage();
  const saved = persistence(storage);
  const state = emptyWorkspace();
  state.tabs = [sessionId];
  state.activeId = sessionId;
  state.chats[sessionId] = chat("submitted");
  saved.saveDraft(sessionId, state.chats[sessionId]!);
  saved.save(state);

  const original = {
    submissionId: "30000000-0000-0000-0000-000000000003",
    expectedHistoryRevision: 0,
    text: "submitted",
    llmSelection: null,
  };
  const journal = {
    ...state,
    chats: { ...state.chats, [sessionId]: withPendingSubmission(chat("submitted"), original) },
  };
  saved.save(journal);

  const restored = saved.load().state.chats[sessionId]!;
  assert.equal(restored.draft, "submitted");
  assert.equal(restored.pending?.status, "uncertain");
  assert.equal(restored.pending?.original.text, "submitted");
  assert.equal(storage.getItem(`${key}.draft.${sessionId}`), null);
});

void test("newer overlays survive a full save while incorporated overlays are removed", () => {
  const storage = new MemoryStorage();
  const saved = persistence(storage);
  const state = emptyWorkspace();
  state.tabs = [sessionId];
  state.activeId = sessionId;
  state.chats[sessionId] = newChat(null);
  saved.save(state);
  saved.saveDraft(sessionId, chat("newer"));

  assert.equal(saved.load().state.chats[sessionId]?.draft, "newer");

  const later = { ...state, chats: { ...state.chats, [sessionId]: chat("cleared") } };
  saved.save(later);
  assert.equal(saved.load().state.chats[sessionId]?.draft, "cleared");
  assert.equal(storage.getItem(`${key}.draft.${sessionId}`), null);
});

void test("cleanup failure keeps the durable workspace usable and can be retried", () => {
  const storage = new MemoryStorage();
  const saved = persistence(storage);
  const state = emptyWorkspace();
  state.tabs = [sessionId];
  state.activeId = sessionId;
  state.chats[sessionId] = chat("current draft");
  storage.values.set(`${key}.draft.${sessionId}`, JSON.stringify(chat("stale draft")));
  const removeItem = storage.removeItem.bind(storage);
  storage.removeItem = () => {
    throw new Error("storage cleanup unavailable");
  };

  const failedCleanup = saved.save(state);
  assert.equal(failedCleanup.cleanupError, "storage cleanup unavailable");
  assert.equal(saved.load().state.chats[sessionId]?.draft, "current draft");

  storage.removeItem = removeItem;
  assert.deepEqual(saved.save(state), { cleanupError: null });
  assert.equal(storage.getItem(`${key}.draft.${sessionId}`), null);
});

void test("confirmed closure clears the removed chat's draft overlay and transcript navigation only", () => {
  const storage = new MemoryStorage();
  const cleared: string[] = [];
  const saved = new WorkspacePersistence(
    () => storage,
    key,
    (id) => cleared.push(id),
  );
  const state = {
    ...emptyWorkspace(),
    tabs: [sessionId, otherId],
    activeId: sessionId,
    chats: { [sessionId]: chat(), [otherId]: chat() },
  };
  saved.save(state);
  saved.saveDraft(sessionId, chat("removed draft"));
  saved.saveDraft(otherId, chat("newer draft"));
  const removed = new Set([sessionId]);

  assert.deepEqual(saved.save(removeWorkspaceSessions(state, removed), removed), {
    cleanupError: null,
  });
  assert.equal(storage.getItem(`${key}.draft.${sessionId}`), null);
  assert.deepEqual(cleared, [sessionId]);
  const restored = saved.load().state;
  assert.equal(restored.activeId, null, "removing membership does not select another chat");
  assert.equal(restored.chats[sessionId], undefined);
  assert.equal(restored.chats[otherId]?.draft, "newer draft");
});

void test("old saved workspaces and their draft overlays are discarded", () => {
  const storage = new MemoryStorage();
  const sentinel = {
    version: 2,
    tabs: [sessionId],
    activeId: sessionId,
    chats: { [sessionId]: newChat(null) },
    lastSelection: null,
  };
  const raw = JSON.stringify(sentinel);
  storage.values.set(key, raw);
  storage.values.set(
    `${key}.draft.${sessionId}`,
    JSON.stringify({ draft: "stale", draftVersion: 1 }),
  );

  const saved = persistence(storage);
  const loaded = saved.load();

  assert.equal(loaded.first, true);
  assert.deepEqual(loaded.state, emptyWorkspace());
  assert.equal(loaded.error, null);
  assert.equal(storage.getItem(key), null);
  assert.equal(storage.getItem(`${key}.draft.${sessionId}`), null);
  assert.deepEqual(saved.load(), { state: emptyWorkspace(), first: true, error: null });
});

void test("a corrupt workspace root is discarded with its overlays", () => {
  const storage = new MemoryStorage();
  storage.values.set(key, "{");
  storage.values.set(`${key}.draft.${sessionId}`, "stale overlay");
  storage.values.set(`${key}.browser.v1.${sessionId}`, "stale layout");
  const saved = persistence(storage);
  assert.deepEqual(saved.load(), { state: emptyWorkspace(), first: true, error: null });
  assert.equal(storage.getItem(key), null);
  assert.equal(storage.getItem(`${key}.draft.${sessionId}`), null);
  assert.equal(storage.getItem(`${key}.browser.v1.${sessionId}`), null);
});

void test("a broken draft falls back to its snapshot without losing other edits or the journal", () => {
  const storage = new MemoryStorage();
  const saved = persistence(storage);
  const original = {
    submissionId: "30000000-0000-0000-0000-000000000003",
    expectedHistoryRevision: 0,
    text: "submitted",
    llmSelection: selection,
  };
  const pending = withPendingSubmission(editDraft(newChat(selection), original.text), original);
  const state = {
    ...emptyWorkspace(),
    tabs: [sessionId, otherId],
    activeId: otherId,
    lastSelection: selection,
    chats: { [sessionId]: pending, [otherId]: chat() },
  };
  saved.save(state);
  const newer = appendDraftImage(chat("keep"), { imageId: "image", width: 3, height: 4 });
  saved.saveDraft(otherId, newer);
  storage.setItem(`${key}.draft.${sessionId}`, "{");

  const loaded = saved.load();
  assert.equal(loaded.error, null);
  assert.equal(loaded.first, false);
  assert.deepEqual(loaded.recoveredDrafts, [sessionId]);
  assert.equal(loaded.state.activeId, otherId);
  assert.deepEqual(loaded.state.lastSelection, selection);
  const restored = loaded.state.chats[sessionId]!;
  assert.equal(restored.draft, original.text);
  assert.deepEqual(restored.selection, selection);
  assert.deepEqual(restored.pending, { ...pending.pending, status: "uncertain" });
  assert.equal(loaded.state.chats[otherId]?.draft, newer.draft);
  assert.deepEqual(loaded.state.chats[otherId]?.draftImages, newer.draftImages);
  assert.equal(storage.getItem(`${key}.draft.${sessionId}`), null);
  assert.deepEqual(saved.load().state, loaded.state);
});

void test("retrying failed draft recovery cleanup rechecks the current overlay", () => {
  const storage = new MemoryStorage();
  const saved = persistence(storage);
  const state = { ...emptyWorkspace(), tabs: [sessionId], chats: { [sessionId]: chat() } };
  saved.save(state);
  const draftKey = `${key}.draft.${sessionId}`;
  storage.setItem(draftKey, "{}");
  storage.removeItem = () => {
    throw new Error("cleanup denied");
  };
  const loaded = saved.load();
  assert.equal(loaded.error, null);
  assert.equal(loaded.cleanupError, "cleanup denied");
  assert.equal(loaded.state.chats[sessionId]?.draft, "");
  storage.removeItem = MemoryStorage.prototype.removeItem.bind(storage);
  saved.saveDraft(sessionId, chat("newer"));
  assert.equal(saved.save(loaded.state).cleanupError, null);
  assert.equal(saved.load().state.chats[sessionId]?.draft, "newer");
});

void test("workspace and draft storage access or discard failures remain errors", () => {
  const storage = new MemoryStorage();
  const saved = persistence(storage);
  storage.getItem = () => {
    throw new Error("storage read unavailable");
  };
  assert.match(saved.load().error ?? "", /storage read unavailable/);

  storage.getItem = MemoryStorage.prototype.getItem.bind(storage);
  storage.values.set(key, "{");
  storage.removeItem = () => {
    throw new Error("storage removal unavailable");
  };
  assert.match(saved.load().error ?? "", /storage removal unavailable/);

  storage.values.set(
    key,
    JSON.stringify({
      ...emptyWorkspace(),
      tabs: [sessionId, otherId],
      activeId: sessionId,
      chats: { [sessionId]: chat(), [otherId]: chat() },
    }),
  );
  storage.setItem(`${key}.draft.${sessionId}`, "{");
  storage.removeItem = MemoryStorage.prototype.removeItem.bind(storage);
  const getItem = MemoryStorage.prototype.getItem.bind(storage);
  storage.getItem = (itemKey) => {
    if (itemKey === `${key}.draft.${otherId}`) throw new Error("draft read unavailable");
    return getItem(itemKey);
  };
  assert.match(saved.load().error ?? "", /draft read unavailable/);
  assert.equal(storage.getItem(`${key}.draft.${sessionId}`), "{");
  storage.getItem = getItem;
  assert.deepEqual(saved.load().recoveredDrafts, [sessionId]);
});

void test("workspace writes validate and propagate storage failures", () => {
  const storage = new MemoryStorage();
  const saved = persistence(storage);
  const invalid = emptyWorkspace();
  invalid.version = 2 as 9;
  assert.throws(() => saved.save(invalid), /Invalid workspace/);

  storage.setItem = () => {
    throw new Error("quota");
  };
  const failing = persistence(storage);
  assert.throws(() => failing.save(emptyWorkspace()), /quota/);
});
