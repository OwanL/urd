import assert from "node:assert/strict";
import test from "node:test";
import { enumerateSessionPages } from "../../src/sessions/SessionPages.ts";
import type { SessionIdPage } from "../../src/sessions/SessionIdPage.ts";

void test("session page enumeration preserves cursors and stops after the final page", async () => {
  const opaqueCursor = "opaque /+?&=#%雪";
  const pages: SessionIdPage[] = [
    { sessionIds: ["first"], nextCursor: opaqueCursor },
    { sessionIds: ["second"], nextCursor: null },
  ];
  const cursors: (string | undefined)[] = [];
  const controller = new AbortController();
  const sessionIds: string[] = [];
  const client = {
    list(cursor?: string) {
      cursors.push(cursor);
      return Promise.resolve(pages[cursors.length - 1]!);
    },
  };

  for await (const page of enumerateSessionPages(client, controller.signal))
    sessionIds.push(...page.sessionIds);

  assert.deepEqual(cursors, [undefined, opaqueCursor]);
  assert.deepEqual(sessionIds, ["first", "second"]);
});

void test("session page enumeration discards a page completed after cancellation", async () => {
  const controller = new AbortController();
  let complete!: (page: SessionIdPage) => void;
  const client = {
    list: () => new Promise<SessionIdPage>((resolve) => (complete = resolve)),
  };
  const nextPage = enumerateSessionPages(client, controller.signal)[Symbol.asyncIterator]().next();

  controller.abort();
  complete({ sessionIds: ["ignored"], nextCursor: null });

  assert.deepEqual(await nextPage, { value: undefined, done: true });
});

void test("session page enumeration rejects a missing terminator instead of accepting a partial list", async () => {
  const incomplete: SessionIdPage = { sessionIds: ["first"], nextCursor: null };
  Reflect.deleteProperty(incomplete, "nextCursor");
  const client = { list: () => Promise.resolve(incomplete) };
  const pages = enumerateSessionPages(client, new AbortController().signal);
  await assert.rejects(pages.next(), /invalid chat list page/);
});

void test("session page enumeration rejects a repeated continuation cursor", async () => {
  const client = { list: () => Promise.resolve({ sessionIds: ["first"], nextCursor: "cursor" }) };
  const pages = enumerateSessionPages(client, new AbortController().signal);
  assert.equal((await pages.next()).done, false);
  await assert.rejects(pages.next(), /invalid chat list page/);
});
