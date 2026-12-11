import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { mkdir } from "node:fs/promises";
import { join } from "node:path";
import test from "node:test";
import { setTimeout as delay } from "node:timers/promises";
import { chromium, type Request, type Response } from "playwright";
import type { PromptQueue } from "../../sessions/inputs/PromptQueue.ts";
import { deferred } from "../support/Deferred.ts";
import { promptQueuePath, startTranscriptHost, waitForRun } from "./TranscriptHost.ts";

function isQueueRead(request: Request, sessionId: string) {
  return (
    request.method() === "GET" && new URL(request.url()).pathname === promptQueuePath(sessionId)
  );
}

async function readQueue(response: Response): Promise<PromptQueue> {
  assert.ok(response.ok());
  return (await response.json()) as PromptQueue;
}

void test("working-directory changes do not refetch the queue; an empty hold and release do", async (t) => {
  const host = await startTranscriptHost(t);
  const id = await host.create();
  const browser = await chromium.launch();
  t.after(() => browser.close());
  let reads = 0;
  let initial!: Promise<Response>;
  const page = await host.browserPage(await browser.newContext(), id, async (page) => {
    page.on("request", (request) => {
      if (isQueueRead(request, id)) reads++;
    });
    initial = page.waitForResponse((response) => isQueueRead(response.request(), id));
  });
  assert.deepEqual(await readQueue(await initial), { sessionId: id, entries: [], held: false });
  for (let index = 0; index < 3; index++) {
    const directory = join(host.directory, `unrelated-${index}`);
    await mkdir(directory);
    await host.client.setWorkingDirectory(id, directory);
    await page.getByText(directory, { exact: true }).waitFor();
  }

  const held = page.waitForResponse(
    async (response) => isQueueRead(response.request(), id) && (await readQueue(response)).held,
  );
  const hold = await host.client.interruptStart(id, { kind: "queue", operationId: randomUUID() });
  assert.ok(hold.interruptId);
  assert.deepEqual(await readQueue(await held), { sessionId: id, entries: [], held: true });
  assert.equal(reads, 2, "only the initial read and queue hold should have fetched the list");

  const released = page.waitForResponse((response) => isQueueRead(response.request(), id));
  assert.equal(
    (await host.client.resumePromptQueue(id, hold.interruptId, randomUUID())).status,
    "released",
  );
  assert.deepEqual(await readQueue(await released), { sessionId: id, entries: [], held: false });
});

void test(
  "a queue claim refreshes the list even after the prompt was admitted",
  { timeout: 30_000 },
  async (t) => {
    const host = await startTranscriptHost(t);
    const id = await host.create();
    const first = host.model.enqueueHeld({ text: "First answer" });
    const second = host.model.enqueueHeld({ text: "Second answer" });
    t.after(first.release);
    t.after(second.release);
    const execution = await host.run(id, "First prompt");
    await first.requested;

    const browser = await chromium.launch();
    t.after(() => browser.close());
    let initial!: Promise<Response>;
    const page = await host.browserPage(await browser.newContext(), id, async (page) => {
      initial = page.waitForResponse((response) => isQueueRead(response.request(), id));
    });
    assert.deepEqual((await readQueue(await initial)).entries, []);
    const submissionId = randomUUID();
    const text = "A remote steering prompt";
    const queued = page.waitForResponse(
      async (response) =>
        isQueueRead(response.request(), id) &&
        (await readQueue(response)).entries.some(
          (entry) => entry.submission.submissionId === submissionId,
        ),
    );
    const { historyRevision } = await host.client.getSnapshot(id);
    await host.client.enqueuePrompt(id, {
      submissionId,
      expectedHistoryRevision: historyRevision,
      llmSelection: host.llmSelection,
      text,
    });
    await queued;
    const signal = AbortSignal.timeout(10_000);
    while (
      !(await host.client.getSnapshot(id, signal)).pendingInputs.some(
        (input) => input.submissionId === submissionId && !input.isClaimed,
      )
    )
      await delay(25, undefined, { signal });
    const remove = page.getByRole("button", { name: `Remove queued input: ${text}` });
    await remove.waitFor();

    const claimed = page.waitForResponse(
      async (response) =>
        isQueueRead(response.request(), id) && (await readQueue(response)).entries.length === 0,
    );
    first.release();
    await second.requested;
    await claimed;
    await remove.waitFor({ state: "hidden" });
    second.release();
    await waitForRun(host.client, id, execution);
  },
);

void test(
  "a hold during the initial queue read causes a follow-up read",
  { timeout: 30_000 },
  async (t) => {
    const host = await startTranscriptHost(t);
    const id = await host.create();
    const browser = await chromium.launch();
    t.after(() => browser.close());
    const release = deferred<void>();
    t.after(() => release.resolve());
    const captured = deferred<PromptQueue>();
    let reads = 0;
    const page = await host.browserPage(await browser.newContext(), id, async (page) => {
      await page.route(`**${promptQueuePath(id)}`, async (route) => {
        if (!isQueueRead(route.request(), id) || ++reads !== 1) return route.fallback();
        const stale = await route.fetch();
        captured.resolve((await stale.json()) as PromptQueue);
        await release.promise;
        await route.fulfill({ response: stale });
      });
    });
    assert.equal((await captured.promise).held, false);
    await host.client.interruptStart(id, { kind: "queue", operationId: randomUUID() });
    await page.getByRole("button", { name: "Resume", exact: true }).waitFor();
    assert.equal(reads, 1);
    release.resolve();
    await page.getByText("Queue held", { exact: true }).waitFor();
    assert.equal(reads, 2);
  },
);

void test("the queue is read again after reconnect even at the same queue version", async (t) => {
  const host = await startTranscriptHost(t);
  const id = await host.create();
  const browser = await chromium.launch();
  t.after(() => browser.close());
  let initial!: Promise<Response>;
  const page = await host.browserPage(await browser.newContext(), id, async (page) => {
    await page.addInitScript(() => {
      const original = window.fetch.bind(window);
      window.fetch = (input, options) => {
        if (!(input instanceof URL) || input.pathname !== "/api/events")
          return original(input, options);
        const forced = new AbortController();
        window.addEventListener("test-disconnect-events", () => forced.abort(), { once: true });
        return original(input, {
          ...options,
          signal: AbortSignal.any([forced.signal, ...(options?.signal ? [options.signal] : [])]),
        });
      };
    });
    initial = page.waitForResponse((response) => isQueueRead(response.request(), id));
  });
  const first = await readQueue(await initial);
  const reconnected = page.waitForRequest(
    (request) => new URL(request.url()).pathname === "/api/events",
  );
  const reread = page.waitForResponse((response) => isQueueRead(response.request(), id));
  await page.evaluate(() => {
    window.dispatchEvent(new Event("test-disconnect-events"));
  });
  await reconnected;
  assert.deepEqual(await readQueue(await reread), first);
});
