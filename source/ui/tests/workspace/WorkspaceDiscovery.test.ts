import assert from "node:assert/strict";
import test from "node:test";
import type { SessionIdPage } from "../../src/sessions/SessionIdPage.ts";
import { WorkspaceDiscovery } from "../../src/workspace/WorkspaceDiscovery.ts";
import { deferred } from "./commands/WorkspaceCommandsFixture.ts";

void test("invalidations coalesce behind a paginated read and only its replacement is applied", async (t) => {
  const lastPage = deferred<SessionIdPage>();
  const paging = deferred<void>();
  const reconciled = deferred<void>();
  const applied: { known: readonly string[]; listed: string[] }[] = [];
  const requests: (string | undefined)[] = [];
  let known = ["old"];
  const sync = new WorkspaceDiscovery(
    {
      list(cursor) {
        requests.push(cursor);
        if (cursor !== undefined) {
          paging.resolve();
          return lastPage.promise;
        }
        return Promise.resolve(
          requests.length === 1
            ? { sessionIds: ["old"], nextCursor: "next" }
            : { sessionIds: ["new"], nextCursor: null },
        );
      },
    },
    {
      knownIds: () => known,
      reconciled({ knownAtStart, listed }) {
        applied.push({ known: knownAtStart, listed: [...listed] });
        reconciled.resolve();
      },
      failed: (cause) => assert.fail(String(cause)),
    },
  );
  t.after(() => sync.pause());
  sync.refresh();
  await paging.promise;
  sync.refresh();
  sync.refresh();
  sync.refresh();
  assert.deepEqual(requests, [undefined, "next"]);
  known = ["old", "local-chat"];
  lastPage.resolve({ sessionIds: ["also-old"], nextCursor: null });
  await reconciled.promise;
  assert.deepEqual(requests, [undefined, "next", undefined]);
  assert.deepEqual(applied, [{ known, listed: ["new"] }]);
});

void test("a failed later page is never applied and discovery retries a complete read", async (t) => {
  t.mock.timers.enable({ apis: ["setTimeout"] });
  const failed = deferred<unknown>();
  const completed = deferred<ReadonlySet<string>>();
  const failure = new Error("Temporary failure loading a later page");
  const requests: (string | undefined)[] = [];
  let applies = 0;
  const sync = new WorkspaceDiscovery(
    {
      list(cursor) {
        requests.push(cursor);
        if (cursor !== undefined) return Promise.reject(failure);
        return Promise.resolve(
          requests.length === 1
            ? { sessionIds: ["partial"], nextCursor: "next" }
            : { sessionIds: ["current"], nextCursor: null },
        );
      },
    },
    {
      knownIds: () => ["current"],
      failed: failed.resolve,
      reconciled({ listed }) {
        applies++;
        completed.resolve(listed);
      },
    },
  );
  t.after(() => sync.pause());
  sync.refresh();
  assert.equal(await failed.promise, failure);
  assert.equal(applies, 0);
  t.mock.timers.tick(500);
  assert.deepEqual([...(await completed.promise)], ["current"]);
  t.mock.timers.tick(60_000);
  assert.deepEqual(requests, [undefined, "next", undefined]);
  assert.equal(applies, 1);
});

void test("pausing discovery aborts an old read and ignores its late answer", async (t) => {
  const oldPage = deferred<SessionIdPage>();
  const current = deferred<ReadonlySet<string>>();
  const applied: string[][] = [];
  let oldSignal: AbortSignal | undefined;
  const sync = new WorkspaceDiscovery(
    {
      list(_, signal) {
        if (oldSignal) return Promise.resolve({ sessionIds: ["new"], nextCursor: null });
        oldSignal = signal;
        return oldPage.promise;
      },
    },
    {
      knownIds: () => ["old"],
      reconciled({ listed }) {
        applied.push([...listed]);
        current.resolve(listed);
      },
      failed: (cause) => assert.fail(String(cause)),
    },
  );
  t.after(() => sync.pause());
  sync.refresh();
  sync.pause();
  assert.equal(oldSignal?.aborted, true);
  sync.refresh();
  oldPage.resolve({ sessionIds: ["old"], nextCursor: null });
  assert.deepEqual([...(await current.promise)], ["new"]);
  assert.deepEqual(applied, [["new"]]);
});
