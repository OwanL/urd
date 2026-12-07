import assert from "node:assert/strict";
import test from "node:test";
import { chromium } from "playwright";
import { startTranscriptHost, waitForRun } from "./TranscriptHost.ts";

void test("streamed prose grows and reveals between arrivals without withholding text", async (t) => {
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
    let painted = false;
    let grew = false;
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
        painted = true;
      const prose = document.querySelector(
        ".transcript-surface:not(.transcript-stage) .message-assistant",
      );
      const block = prose?.closest(".transcript-block");
      const content =
        block?.querySelector(":scope > [data-live-height-content]") ?? block?.firstElementChild;
      const height = block?.getBoundingClientRect().height ?? 0;
      const natural = content?.getBoundingClientRect().height ?? 0;
      if (height > 0.5 && natural - height > 1) grew = true;
      if (painted && grew) return { painted, grew };
      priorStart = start;
      priorLength = length;
    }
    return { painted, grew };
  });
  const prompt = "Stream a reply";
  const reply = host.model.enqueueHeld({ text, chunkSize: 34, delayMs: 210 });
  t.after(reply.release);
  const execution = await host.run(id, prompt);
  await page
    .locator(".transcript-surface:not(.transcript-stage) .message-user")
    .getByText(prompt)
    .waitFor();
  reply.release();
  const result = await sampled;
  assert.ok(result.painted, "the paint edge moved while the received DOM text was unchanged");
  assert.ok(
    result.grew,
    `committed prose block grew through intermediate layout heights: ${JSON.stringify(result)}`,
  );

  await page.emulateMedia({ reducedMotion: "reduce" });
  await page.waitForFunction(
    () =>
      document.documentElement.hasAttribute("data-reduced-motion") &&
      ![...CSS.highlights.keys()].some((name) => name.startsWith("urd-streaming-")),
  );
  const reduced = await page.evaluate(async () => {
    let maxDifference = 0;
    for (let frame = 0; frame < 30; frame++) {
      await new Promise<number>((resolve) => requestAnimationFrame(resolve));
      const prose = document.querySelector(
        ".transcript-surface:not(.transcript-stage) .message-assistant",
      );
      const block = prose?.closest(".transcript-block");
      const content =
        block?.querySelector(":scope > [data-live-height-content]") ?? block?.firstElementChild;
      if (block && content)
        maxDifference = Math.max(
          maxDifference,
          Math.abs(block.getBoundingClientRect().height - content.getBoundingClientRect().height),
        );
    }
    return maxDifference;
  });
  assert.ok(reduced < 1, `reduced motion must not animate block height: ${reduced}`);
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

void test("tool drafts animate entry, preview growth and the handoff to a durable row", async (t) => {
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
    let entered = false;
    let grew = false;
    let settled = false;
    let shrank = false;
    let previewHeight = 0;
    let advanced = false;
    let firstLength: number | undefined;
    let draftKey = "";
    let durableKey = "";
    let sawDrafting = false;
    let durableStatus = "";
    while (performance.now() < deadline) {
      await new Promise<number>((resolve) => requestAnimationFrame(resolve));
      const surface = document.querySelector(".transcript-surface:not(.transcript-stage)");
      const preview = surface?.querySelector(".tool-row-draft-preview-content");
      const text = preview?.textContent ?? "";
      const motion = surface?.querySelector(".tool-call-motion");
      const height = motion?.getBoundingClientRect().height ?? 0;
      const natural = motion?.firstElementChild?.getBoundingClientRect().height ?? 0;
      if (motion && firstLength === undefined) firstLength = text.length;
      if (height > 0.5 && natural - height > 1) {
        if (text.length === firstLength) entered = true;
        if (text.length > (firstLength ?? 0)) grew = true;
      }
      if (text === expected) {
        previewHeight = natural;
        if (Math.abs(natural - height) < 1) settled = true;
      }
      draftKey ||= motion?.getAttribute("data-streaming-draft") ?? "";
      const durable = surface?.querySelector(
        '[data-tool-row-kind="call"][data-tool-call-id="streamed-bash"]',
      );
      if (durable) {
        durableKey =
          durable.closest("[data-transcript-row]")?.getAttribute("data-transcript-row") ?? "";
        durableStatus = durable.getAttribute("data-tool-status") ?? "";
      }
      if (!preview && previewHeight) {
        const row = durable?.closest(".transcript-block") ?? motion;
        const current = row?.getBoundingClientRect().height ?? 0;
        const target = row?.firstElementChild?.getBoundingClientRect().height ?? 0;
        if (current > target + 1 && current < previewHeight - 1) shrank = true;
      }
      if (motion?.querySelector('[data-tool-row-kind="draft"]')?.textContent?.includes("Drafting"))
        sawDrafting = true;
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
        advanced = true;
      if (durableKey && advanced && settled && shrank) break;
      previousText = text;
      previousStart = start;
    }
    return {
      sawPreview,
      sawPartialText,
      sawFullText,
      sawTitleHighlight,
      advanced,
      entered,
      grew,
      settled,
      shrank,
      draftKey,
      durableKey,
      sawDrafting,
      durableStatus,
    };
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
  assert.ok(result.sawDrafting, `the draft status was truthful: ${JSON.stringify(result)}`);
  assert.ok(
    result.draftKey && result.durableKey,
    `draft and durable row rendered: ${JSON.stringify(result)}`,
  );
  assert.equal(result.durableKey, result.draftKey, "the durable tool retains the draft entry key");
  assert.ok(
    ["pending", "running", "completed"].includes(result.durableStatus),
    `durable tool status: ${JSON.stringify(result)}`,
  );
  assert.ok(
    result.entered,
    `tool outer entered through intermediate heights: ${JSON.stringify(result)}`,
  );
  assert.ok(result.grew, `tool outer grew with the argument preview: ${JSON.stringify(result)}`);
  assert.ok(result.settled, `tool outer settled at its natural height: ${JSON.stringify(result)}`);
  assert.ok(
    result.shrank,
    `tool outer shrank through intermediate heights: ${JSON.stringify(result)}`,
  );
  await waitForRun(host.client, id, execution);
});
