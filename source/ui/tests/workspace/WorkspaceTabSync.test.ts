import assert from "node:assert/strict";
import test from "node:test";
import { WorkspaceTabSync, type WorkspaceTabView } from "../../workspace/WorkspaceTabSync.ts";
import { changeTabLayout, orderedWorkspaceTabs } from "../../workspace/WorkspaceTabs.ts";
import { WorkspaceTabsClient } from "../../workspace/WorkspaceTabsClient.ts";
import { startHttpServer } from "../support/HttpTestServer.ts";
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

void test(
  "retry after a layout timeout supersedes a stalled reconnect read",
  { timeout: 5_000 },
  async (t) => {
    const first = deferred<void>();
    const reconnect = deferred<void>();
    const recovered = deferred<void>();
    const deadline = new AbortController();
    const timeout = t.mock.method(AbortSignal, "timeout", () => deadline.signal, { times: 1 });
    const server = await startHttpServer((_, response) => {
      if (server.requests.length === 1) return first.resolve();
      if (server.requests.length === 2) return reconnect.resolve();
      response.writeHead(200, { "Content-Type": "application/json" });
      response.end(JSON.stringify({ ...initial, tabs: [] }));
    });
    t.after(() => server.close());
    const sync = new WorkspaceTabSync(new WorkspaceTabsClient(server.origin), (view) => {
      if (view.canArrange) recovered.resolve();
    });
    t.after(() => sync.close());
    sync.refresh();
    await first.promise;
    assert.deepEqual(timeout.mock.calls[0]!.arguments, [15_000]);
    sync.refresh();
    deadline.abort();
    await reconnect.promise;
    assert.equal(sync.view.readFailed, true);
    sync.retry();
    await recovered.promise;
    assert.equal(sync.view.error, null);
    assert.equal(server.requests.length, 3);
  },
);

void test("a streamed return advances the layout even if a stale read is in flight", async () => {
  const started = deferred<void>();
  const reply = deferred<typeof initial>();
  const finished = deferred<void>();
  let reads = 0;
  const sync = new WorkspaceTabSync(
    {
      read: () => (++reads === 1 ? Promise.resolve(initial) : reply.promise),
      change: () => Promise.reject(new Error("a return is not a client write")),
    },
    ({ layout }) => {
      if (layout?.revision === 0) started.resolve();
      if (layout?.revision === 1 && replySettled) finished.resolve();
    },
  );
  let replySettled = false;
  sync.refresh();
  await started.promise;
  sync.refresh();
  sync.returnTab("a", 1);
  const returned = { ...initial, revision: 1, tabs: ["b", "c", "a"] };
  assert.deepEqual(sync.view.layout, returned);
  assert.equal(sync.view.canArrange, true);
  replySettled = true;
  reply.resolve(initial);
  await finished.promise;
  assert.deepEqual(sync.view.layout, returned);
  assert.equal(reads, 2);
  sync.close();
});

void test("a return across a revision gap appends immediately then reconciles with the host", async () => {
  const started = deferred<void>();
  const recovered = deferred<void>();
  const snapshot = { revision: 3, tabs: ["a", "b", "c"], pinnedCount: 1 };
  let reads = 0;
  const sync = new WorkspaceTabSync(
    {
      read: () => Promise.resolve(++reads === 1 ? initial : snapshot),
      change: () => Promise.reject(new Error("a return is not a client write")),
    },
    ({ layout }) => {
      if (layout?.revision === 0) started.resolve();
      if (layout?.revision === snapshot.revision) recovered.resolve();
    },
  );
  sync.refresh();
  await started.promise;
  sync.returnTab("a", 2);
  assert.deepEqual(sync.view.layout?.tabs, ["b", "c", "a"]);
  assert.equal(sync.view.canArrange, false);
  await recovered.promise;
  assert.deepEqual(sync.view.layout, snapshot, "a newer manual edit takes priority");
  assert.equal(sync.view.canArrange, true);
  sync.close();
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
