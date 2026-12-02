import assert from "node:assert/strict";
import test from "node:test";
import { chromium } from "playwright";
import { createServer } from "vite";

void test("a cold transcript recovers and streams text without reloading unrelated data", async (t) => {
  const server = await createServer({
    configFile: false,
    optimizeDeps: { noDiscovery: true },
    server: { port: 0 },
    appType: "custom",
  });
  t.after(() => server.close());
  server.middlewares.use((request, response, next) => {
    if (request.url?.split("?")[0] !== "/streaming-test") return next();
    response.setHeader("Content-Type", "text/html");
    response.end(
      '<!doctype html><script type="module" src="/tests/browser/StreamingTranscriptFixture.tsx"></script>',
    );
  });
  await server.listen();
  const browser = await chromium.launch();
  t.after(() => browser.close());
  const page = await browser.newPage();
  await page.goto(`${server.resolvedUrls!.local[0]}streaming-test?cold`);

  const reads = () => page.evaluate(() => window.streamingTranscript.reads);
  const body = (revision: number, segment: number, state = "open") =>
    page.getByText(`Revision ${revision} · Segment ${segment} · ${state}`);
  const renderEffects = () =>
    page.evaluate(async () => {
      for (let index = 0; index < 4; index++)
        await new Promise<void>((resolve) => requestAnimationFrame(() => resolve()));
    });

  const conversation = page.getByRole("region", { name: "Conversation" });
  await page.waitForFunction(() => window.streamingTranscript?.reads.snapshots > 0);
  assert.equal((await conversation.innerText()).trim(), "Loading conversation…");
  await page.evaluate(() => window.streamingTranscript.failColdSnapshot());
  const refresh = conversation.getByRole("button", { name: "Refresh" });
  await refresh.waitFor();
  assert.doesNotMatch(await conversation.innerText(), /Loading|Request accepted/);
  await refresh.click();
  await body(7, 1).waitFor();
  assert.equal(await conversation.getByText("Loading conversation…").count(), 0);
  await renderEffects();
  const initial = await reads();
  assert.equal(initial.questions, 1);
  assert.ok(initial.snapshots > 0 && initial.positions > 0);

  await page.evaluate(() => window.streamingTranscript.extend(3, 450));
  await body(7, 3).waitFor();
  await page.evaluate(() => window.streamingTranscript.extend(4, 490));
  await body(7, 4).waitFor();
  await renderEffects();
  assert.deepEqual(await reads(), initial);

  // An extent after the server took the response snapshot must be applied locally
  // once the new structural window is accepted, not lost or fetched again.
  await page.evaluate(async () => {
    const stream = window.streamingTranscript;
    const started = stream.holdNextPosition();
    stream.queue();
    await started;
    stream.extend(6, 600);
    stream.releasePosition();
  });
  await page.getByText("Next message").waitFor();
  await body(7, 6).waitFor();
  await renderEffects();
  assert.deepEqual(await reads(), {
    snapshots: initial.snapshots + 1,
    questions: initial.questions,
    positions: initial.positions + 1,
  });

  await page.evaluate(() => window.streamingTranscript.ask(["First"]));
  await page.getByText("First?").waitFor();
  await page.evaluate(() => window.streamingTranscript.ask(["First", "Second"]));
  await page.getByRole("button", { name: "Next question" }).click();
  await page.getByText("Second?").waitFor();
  assert.equal((await reads()).questions, initial.questions + 2);

  // Invalid tail identity calls for one repair read, not a request per new token
  // if that read fails. The previous body remains visible and retry is explicit.
  await renderEffects();
  const beforeFailure = await reads();
  await page.evaluate(() => {
    const stream = window.streamingTranscript;
    stream.failReads(true);
    stream.extend(7, 640, true);
  });
  await page.getByRole("button", { name: "Retry", exact: true }).waitFor();
  await body(7, 6).waitFor();
  await page.evaluate(() => window.streamingTranscript.extend(8, 700, true));
  await renderEffects();
  assert.deepEqual(await reads(), { ...beforeFailure, positions: beforeFailure.positions + 1 });

  await page.evaluate(() => window.streamingTranscript.failReads(false));
  await page.getByRole("button", { name: "Retry", exact: true }).click();
  await body(7, 8).waitFor();

  const beforeReconnect = await reads();
  await page.evaluate(() => window.streamingTranscript.reconnect());
  await page.waitForFunction((before) => {
    const next = window.streamingTranscript.reads;
    return (
      next.snapshots > before.snapshots &&
      next.questions > before.questions &&
      next.positions > before.positions
    );
  }, beforeReconnect);
  await body(7, 8).waitFor();
  await page.evaluate(() => window.streamingTranscript.settleAndEdit());
  await body(8, 1, "closed").waitFor();
  assert.equal(await page.getByText("Next message").count(), 0);
});
