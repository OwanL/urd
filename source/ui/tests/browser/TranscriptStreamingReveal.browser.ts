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

void test("streamed tool argument preview paints between chunks without withholding text", async (t) => {
  const host = await startTranscriptHost(t);
  const id = await host.create();
  const browser = await chromium.launch({ channel: "chromium" });
  t.after(() => browser.close());
  const page = await host.browserPage(await browser.newContext(), id);
  await page.getByRole("region", { name: "Conversation" }).waitFor();
  const command = `printf '%s' '${"paced argument preview ".repeat(12)}'`;
  const sampled = page.evaluate(async (expected) => {
    const deadline = performance.now() + 12_000;
    let previousStart: number | undefined;
    let previousText = "";
    let sawPreview = false;
    let sawPartialText = false;
    let sawFullText = false;
    let sawTitleHighlight = false;
    while (performance.now() < deadline) {
      await new Promise<number>((resolve) => requestAnimationFrame(resolve));
      const surface = document.querySelector(".transcript-surface:not(.transcript-stage)");
      const preview = surface?.querySelector(".tool-row-draft-preview-content");
      const text = preview?.textContent ?? "";
      const hidden = CSS.highlights.get("urd-streaming-0");
      const previewRange = [...(hidden ?? [])].find((range) =>
        preview?.contains(range.startContainer),
      );
      if (!sawTitleHighlight) {
        const title = surface?.querySelector(".tool-call-header .tool-row-title");
        sawTitleHighlight = [...CSS.highlights].some(
          ([name, ranges]) =>
            name.startsWith("urd-streaming-") &&
            [...ranges].some((range) => title?.contains(range.startContainer)),
        );
      }
      if (preview) sawPreview = true;
      if (text.length > 0 && text.length < expected.length && expected.startsWith(text))
        sawPartialText = true;
      if (text === expected) sawFullText = true;
      const start = previewRange?.startOffset;
      if (
        text === expected &&
        text === previousText &&
        start !== undefined &&
        previousStart !== undefined &&
        start > previousStart
      )
        return { sawPreview, sawPartialText, sawFullText, sawTitleHighlight, advanced: true };
      previousText = text;
      previousStart = start;
    }
    return { sawPreview, sawPartialText, sawFullText, sawTitleHighlight, advanced: false };
  }, command);
  const prompt = "Stream a tool call";
  const toolReply = host.model.enqueueHeld({
    text: "",
    toolCall: { id: "streamed-bash", name: "bash", arguments: { command } },
    streamToolArguments: true,
    chunkSize: 110,
    delayMs: 900,
  });
  t.after(toolReply.release);
  const execution = await host.run(id, prompt);
  await page
    .locator(".transcript-surface:not(.transcript-stage) .message-user")
    .getByText(prompt)
    .waitFor();
  toolReply.release();
  const result = await sampled;
  assert.ok(result.sawPreview, `tool draft preview rendered: ${JSON.stringify(result)}`);
  assert.ok(result.sawPartialText, `preview text arrived in chunks: ${JSON.stringify(result)}`);
  assert.ok(result.sawFullText, `complete received text was in the DOM: ${JSON.stringify(result)}`);
  assert.ok(result.advanced, `preview paint advanced between arrivals: ${JSON.stringify(result)}`);
  assert.ok(result.sawTitleHighlight, `new tool title was highlighted: ${JSON.stringify(result)}`);
  await waitForRun(host.client, id, execution);
});
