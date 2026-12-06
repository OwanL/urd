import assert from "node:assert/strict";
import test from "node:test";
import { chromium } from "playwright";
import { startTranscriptHost, waitForRun } from "./TranscriptHost.ts";

void test("streamed prose advances between arrivals without changing transcript text", async (t) => {
  const host = await startTranscriptHost(t);
  const id = await host.create();
  const browser = await chromium.launch({ channel: "chromium" });
  t.after(() => browser.close());
  const page = await host.browserPage(await browser.newContext(), id);
  await page.getByRole("region", { name: "Conversation" }).waitFor();
  const text = "A steady stream can make a bursty answer easier to read. ".repeat(5).trim();
  const sampled = page.evaluate(async () => {
    const deadline = performance.now() + 8000;
    let priorLength = 0;
    let priorStart: number | undefined;
    while (performance.now() < deadline) {
      await new Promise<number>((resolve) => requestAnimationFrame(resolve));
      const length =
        document.querySelector(".transcript-surface:not(.transcript-stage) .message-assistant")
          ?.textContent?.length ?? 0;
      const hidden = CSS.highlights.get("urd-streaming-0");
      const start = hidden?.values().next().value?.startOffset;
      if (
        length === priorLength &&
        start !== undefined &&
        priorStart !== undefined &&
        start > priorStart
      )
        return true;
      priorStart = start;
      priorLength = length;
    }
    return false;
  });
  const execution = await host.run(id, "Stream a reply", { text, chunkSize: 34, delayMs: 210 });
  assert.ok(await sampled, "the paint edge moved while the received DOM text was unchanged");

  await page.emulateMedia({ reducedMotion: "reduce" });
  await page.waitForFunction(
    () =>
      document.documentElement.hasAttribute("data-reduced-motion") &&
      ![...CSS.highlights.keys()].some((name) => name.startsWith("urd-streaming-")),
  );
  await waitForRun(host.client, id, execution);
  const prose = page.locator(".transcript-surface:not(.transcript-stage) .message-assistant");
  await page.waitForFunction((expected) => {
    const prose = document.querySelector(
      ".transcript-surface:not(.transcript-stage) .message-assistant",
    );
    return prose?.textContent === expected && !CSS.highlights.has("urd-streaming-0");
  }, text);
  assert.equal(await prose.textContent(), text);
});
