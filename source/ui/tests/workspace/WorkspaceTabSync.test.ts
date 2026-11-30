import assert from "node:assert/strict";
import test from "node:test";
import { WorkspaceTabSync, type WorkspaceTabView } from "../../workspace/WorkspaceTabSync.ts";
import { changeTabLayout, orderedWorkspaceTabs } from "../../workspace/WorkspaceTabs.ts";
import { deferred } from "./WorkspaceCommandsFixture.ts";

const initial = { revision: 0, tabs: ["a", "b", "c"], pinnedCount: 0 };
const pinB = { sessionId: "b", pinned: true };

void test("tab layout stays in pin groups and never adds or deletes local chats", () => {
  const pinned = changeTabLayout(changeTabLayout(initial, pinB), { sessionId: "c", pinned: true });
  const moved = changeTabLayout(pinned, { sessionId: "b", beforeId: null });
  assert.deepEqual(moved.tabs, ["c", "b", "a"]);
  assert.equal(moved.pinnedCount, 2);
  const unpinned = changeTabLayout(moved, { sessionId: "c", pinned: false });
  assert.deepEqual(unpinned.tabs, ["b", "c", "a"]);
  assert.equal(unpinned.pinnedCount, 1);
  assert.deepEqual(orderedWorkspaceTabs(["new", "a", "b"], unpinned), ["b", "a", "new"]);
});

void test("a stale write replaces the preview and discards queued edits without replay", async () => {
  const replied = deferred<{
    layout: typeof initial;
    conflict: boolean;
  }>();
  const read = deferred<WorkspaceTabView>();
  const refreshed = deferred<WorkspaceTabView>();
  const requests: unknown[] = [];
  const remote = { ...initial, revision: 1, tabs: ["c", "a", "b"], pinnedCount: 1 };
  let reads = 0;
  const sync = new WorkspaceTabSync(
    {
      read: () => Promise.resolve(++reads === 1 ? initial : remote),
      change(revision, change) {
        requests.push({ revision, change });
        return replied.promise;
      },
    },
    (view) => {
      if (view.layout?.revision === 0) read.resolve(view);
      if (reads === 2) refreshed.resolve(view);
    },
  );
  sync.refresh();
  await read.promise;
  assert.equal(sync.arrange(pinB), true);
  assert.deepEqual(sync.view.layout?.tabs, ["b", "a", "c"]);
  assert.equal(sync.arrange({ sessionId: "a", beforeId: null }), true);
  assert.deepEqual(sync.view.layout?.tabs, ["b", "c", "a"]);
  sync.refresh();
  sync.refresh();
  assert.equal(reads, 1);
  replied.resolve({ layout: remote, conflict: true });
  const view = await refreshed.promise;
  assert.deepEqual(requests, [{ revision: 0, change: pinB }]);
  assert.deepEqual(view.layout, remote);
  assert.match(view.error!, /changed/);
  sync.close();
});
